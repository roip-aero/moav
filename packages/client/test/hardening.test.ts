import { expect, it, vi, onTestFinished } from 'vitest';
import { CommunicationClient, MoavProtocolError, MoavConnectionError, MoavDeliveryGapError } from '../src/index.js';
import {
  ack,
  batch,
  byPath,
  catalogOf,
  FakeFetch,
  hubFactory,
  json,
  KEY,
  snapshotChunk,
  snapshotComplete,
  systemInfo,
  tick,
} from './helpers/fakes.js';

async function setup(logger = { warn: vi.fn(), error: vi.fn() }) {
  const fake = new FakeFetch().respond(
    byPath({ 'system/info': json(systemInfo()), catalog: json(catalogOf([{ id: KEY.signalId, valueType: 'int32' }])) }),
  );
  const { factory, hubs } = hubFactory((hub) => {
    hub.autoAck = false;
    hub.onInvoke = async (_, method, args) => {
      if (method === 'Unsubscribe') return true;
      const result = ack((args[0] as { subscriptionId: string }).subscriptionId);
      hub.emit('SubscriptionAck', result);
      return result;
    };
  });
  const client = new CommunicationClient({
    retry: { maxAttempts: 1 },
    baseUrl: 'http://gateway.test',
    fetch: fake.fetch,
    hubConnectionFactory: factory,
    logger,
  });
  onTestFinished(() => client.dispose());
  await client.connect();
  const hub = hubs[0];
  if (!hub) throw new Error('No hub created');
  const subscribe = (includeSnapshot = false) => client.subscribeSignals({ streams: [KEY], includeSnapshot });
  return { client, hub, subscribe, logger, fake };
}

it('observes async batch and error failures without delaying other callbacks', async () => {
  const { hub, subscribe, logger } = await setup();
  const handle = await subscribe();
  const fail = async () => {
    await Promise.resolve();
    throw new Error('consumer');
  };
  handle.onBatch(fail);
  handle.onError(fail);
  const received = vi.fn();
  handle.onBatch(received);
  hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
  expect(received).toHaveBeenCalledOnce();
  hub.simulateClose(new Error('transport closed'));
  await tick();
  expect(logger.error).toHaveBeenCalledTimes(2);
});

function gap(id: string) {
  return { ...batch(id, 1), afterBatchSequence: '1', lost: '1', reason: 'queueOverflow', closed: true };
}

it.each(['throw', 'reject'])('isolates loggers that %s during recovery and cleanup', async (mode) => {
  const log = vi.fn(() => {
    if (mode === 'throw') throw new Error('logger');
    return Promise.reject(new Error('logger'));
  });
  const { hub, client, subscribe, fake } = await setup({ warn: log, error: log });
  const first = await subscribe();
  hub.emit('DeliveryGap', gap(first.subscriptionId));
  expect(first.state).toBe('faulted');
  const second = await subscribe();
  hub.emit('SignalBatch', { ...batch(second.subscriptionId, 1), observations: null });
  expect(second.state).toBe('faulted');
  fake.respond(json({}, 503), json(systemInfo()));
  await client.getSystemInfo(); // Consume the original repeating responder before reconnect.
  hub.simulateReconnecting();
  hub.simulateReconnected();
  await client.connect();
  const third = await subscribe();

  hub.onInvoke = async () => null;
  await expect(third.unsubscribe()).rejects.toBeInstanceOf(MoavConnectionError);
  expect(hub.stopCount).toBe(1);
  expect(log.mock.calls.length).toBeGreaterThanOrEqual(4);
  await tick();
});

it('delivers accepted batches between snapshot completion and a same-turn closing gap', async () => {
  const { hub, subscribe } = await setup();
  const handle = await subscribe(true);
  const id = handle.subscriptionId;
  const order: string[] = [];
  void handle.snapshot.then(() => order.push('snapshot'));
  handle.onBatch((b) => order.push(b.batchSequence));
  handle.onError(() => order.push('gap'));
  const iterator = handle[Symbol.asyncIterator]();
  hub.emit('Snapshot', snapshotChunk(id, 10));
  hub.emit('SnapshotComplete', snapshotComplete(id));
  hub.emit('SignalBatch', batch(id, 1, 11));
  hub.emit('DeliveryGap', gap(id));
  await handle.closed;
  expect(order).toEqual(['snapshot', '1', 'gap']);
  expect((await iterator.next()).value).toEqual(batch(id, 1, 11));
  await expect(iterator.next()).rejects.toBeInstanceOf(MoavDeliveryGapError);
});

it('reserves deferred backlog before a newer batch satisfies an iterator', async () => {
  const { hub, subscribe } = await setup();
  const handle = await subscribe();
  const send = (n: number) => hub.emit('SignalBatch', batch(handle.subscriptionId, n, n));
  send(1);
  const remove = handle.onBatch(vi.fn());
  const iterator = handle[Symbol.asyncIterator]();
  const first = iterator.next();
  send(2);
  remove();
  expect((await first).value).toEqual(batch(handle.subscriptionId, 1, 1));
  expect((await iterator.next()).value).toEqual(batch(handle.subscriptionId, 2, 2));
});

it.each(['reject', 'malformed'])('ignores a previous transport release after reconnect (%s)', async (mode) => {
  const { client, hub } = await setup();
  const subscribe = () => client.subscribeSignals({ streams: [KEY], subscriptionId: 'repeat', includeSnapshot: false });
  const old = await subscribe();
  const oldId = hub.wireId(0);
  const original = hub.onInvoke;
  let finish!: () => void;
  hub.onInvoke = () =>
    new Promise((resolve, reject) => {
      finish = () => (mode === 'reject' ? reject(new Error('old')) : resolve(null));
    });
  const release = old.unsubscribe();
  hub.simulateReconnecting();
  hub.simulateReconnected();
  await client.connect();
  hub.onInvoke = original;
  const fresh = await subscribe();
  finish();
  await release;
  expect(hub.stopCount).toBe(0);
  expect(fresh.state).toBe('live');
  const id = hub.wireId(1);
  expect(id).not.toBe(oldId);
  hub.emit('DeliveryGap', gap(oldId));
  hub.emit('SignalBatch', batch(id, 1, 1));
  expect(fresh.ack.subscriptionId).toBe('repeat');
  expect((await fresh[Symbol.asyncIterator]().next()).value).toEqual(batch('repeat', 1, 1));
});

it.each([
  { delivery: 'latest' },
  { qualityPolicy: 'validMeasurements' },
  { intervalMs: 50 },
  { includeSnapshot: false },
])('rejects a contradictory effective policy %o', async (change) => {
  const { hub, subscribe } = await setup();
  const original = hub.onInvoke;
  hub.onInvoke = async (h, m, args) => {
    const result = await original(h, m, args);
    if (m === 'Unsubscribe') return result;
    const a = result as ReturnType<typeof ack>;
    return { ...a, effective: { ...a.effective, ...change } };
  };
  await expect(subscribe(true)).rejects.toBeInstanceOf(MoavProtocolError);
  expect(hub.invocations.filter((i) => i.method === 'Unsubscribe')).toHaveLength(1);
});

it('isolates successive subscriptions with the same public ID on one transport', async () => {
  const { client, hub } = await setup();
  const subscribe = () => client.subscribeSignals({ streams: [KEY], subscriptionId: 'local', includeSnapshot: false });
  await (await subscribe()).unsubscribe();
  const handle = await subscribe();
  expect(hub.wireId(1)).not.toBe(hub.wireId(0));
  hub.emit('DeliveryGap', gap(hub.wireId(0)));
  expect(handle.state).toBe('live');
  hub.emit('DeliveryGap', gap(hub.wireId(1)));
  expect(handle.deliveryGaps[0]?.subscriptionId).toBe('local');
});
it('correlates subscription diagnostics with the public and wire IDs', async () => {
  const { client, hub, logger } = await setup();
  await client.subscribeSignals({ streams: [KEY], subscriptionId: 'panel-a', includeSnapshot: false });
  hub.emit('DeliveryGap', gap(hub.wireId()));
  expect(logger.warn).toHaveBeenCalledWith(expect.stringContaining('panel-a'));
  expect(logger.warn).toHaveBeenCalledWith(expect.stringContaining(hub.wireId()));
});
