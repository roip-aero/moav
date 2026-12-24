import { afterEach, describe, expect, it } from 'vitest';
import {
  CommunicationClient,
  MoavConnectionError,
  MoavDeliveryGapError,
  MoavProtocolError,
  MoavSubscriptionError,
  parseHubError,
} from '../src/index.js';
import type { DeliveryGap, SignalBatch, SignalSubscription, SubscriptionAck } from '../src/index.js';
import type { FakeHub } from './helpers/fakes.js';
import {
  ack,
  batch,
  FakeFetch,
  catalogOf,
  hubFactory,
  json,
  KEY,
  observation,
  snapshotChunk,
  snapshotComplete,
  systemInfo,
  tick,
} from './helpers/fakes.js';

const clients: CommunicationClient[] = [];

async function connected(configure?: (hub: FakeHub) => void, capacity?: number) {
  const fake = new FakeFetch().respond(json(systemInfo()));
  const { factory, hubs } = hubFactory(configure);
  const client = new CommunicationClient({
    baseUrl: 'http://gateway.test',
    fetch: fake.fetch,
    hubConnectionFactory: factory,
    subscriptionBufferCapacity: capacity,
  });
  clients.push(client);
  await client.connect();
  const hub = hubs[0];
  if (!hub) {
    throw new Error('no hub');
  }
  return { client, hub, hubs, fake };
}

afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose()));
});

type SubscribeRequest = { subscriptionId: string; includeSnapshot: boolean };

/** Scripts the gateway's reply to SubscribeSignals. `before` runs before the invocation result is returned. */
function onSubscribe(
  hub: FakeHub,
  script: (id: string, request: SubscribeRequest) => SubscriptionAck | Promise<SubscriptionAck>,
) {
  hub.onInvoke = async (_hub, method, args) => {
    if (method === 'Unsubscribe') {
      return true;
    }
    const request = args[0] as SubscribeRequest;
    return script(request.subscriptionId, request);
  };
}

async function take(handle: SignalSubscription, count: number): Promise<SignalBatch[]> {
  const result: SignalBatch[] = [];
  if (count === 0) {
    return result;
  }
  for await (const b of handle) {
    result.push(b);
    if (result.length === count) {
      break;
    }
  }
  return result;
}

describe('connect', () => {
  it('shares concurrent attempts and is idempotent', async () => {
    const fake = new FakeFetch().respond(json(systemInfo()));
    const { factory, hubs } = hubFactory();
    const client = new CommunicationClient({
      baseUrl: 'http://gateway.test',
      fetch: fake.fetch,
      hubConnectionFactory: factory,
    });
    clients.push(client);
    await Promise.all([client.connect(), client.connect(), client.connect()]);
    await client.connect();
    expect(hubs).toHaveLength(1);
    // One compatibility check before the transport starts and one session read once it is up.
    expect(fake.requests.filter((r) => r.url.endsWith('/system/info'))).toHaveLength(2);
    expect(client.connectionState).toBe('connected');
  });

  it('requires connect() before subscribing', async () => {
    const client = new CommunicationClient({ baseUrl: 'http://gateway.test', fetch: new FakeFetch().fetch });
    clients.push(client);
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toBeInstanceOf(MoavConnectionError);
  });

  it('can reconnect after disconnect', async () => {
    const { client, hubs, hub } = await connected();
    await client.disconnect();
    expect(hub.stopCount).toBe(1);
    expect(client.connectionState).toBe('disconnected');
    await client.connect();
    expect(hubs).toHaveLength(2);
    expect(client.connectionState).toBe('connected');
  });
});

describe('subscription routing and ordering', () => {
  it('follows the event order: SubscriptionAck, Snapshot, SnapshotComplete, batches, then the invocation result', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, async (id) => {
      hub.emit('SubscriptionAck', ack(id));
      hub.emit('Snapshot', snapshotChunk(id, 7));
      hub.emit('SnapshotComplete', snapshotComplete(id));
      hub.emit('SignalBatch', batch(id, 1, 11));
      hub.emit('SignalBatch', batch(id, 2, 12, 13));
      await tick();
      return ack(id);
    });
    const handle = await client.subscribeSignals({ streams: [KEY], delivery: 'everyObservation' });
    expect(handle.state).toBe('live');
    expect(handle.ack.accepted).toBe(true);
    const snapshot = await handle.snapshot;
    expect(snapshot[0]?.latest?.value).toBe(7);
    const batches = await take(handle, 2);
    expect(batches.map((b) => b.batchSequence)).toEqual(['1', '2']);
    expect(batches.flatMap((b) => b.observations.map((o) => o.ingestionSequence))).toEqual(['11', '12', '13']);
    const request = hub.subscribeRequests()[0];
    expect(request).toMatchObject({ includeSnapshot: true, delivery: 'everyObservation' });
    expect(request?.streams).toEqual([KEY]);
  });

  it('rejects and releases an accepted result without a SubscriptionAck event', async () => {
    const { client, hub } = await connected();
    hub.autoAck = false;
    onSubscribe(hub, (id) => {
      hub.emit('SignalBatch', batch(id, 1, 11));
      return ack(id);
    });
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toMatchObject({ name: 'MoavProtocolError' });
    expect(hub.invocations.filter((i) => i.method === 'Unsubscribe')).toHaveLength(1);
  });

  it('routes by subscription ID and ignores events of other subscriptions', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const a = await client.subscribeSignals({ streams: [KEY], subscriptionId: 'sub-a', includeSnapshot: false });
    const b = await client.subscribeSignals({ streams: [KEY], subscriptionId: 'sub-b', includeSnapshot: false });
    hub.emit('SignalBatch', batch(hub.wireId(1), 1, 1));
    hub.emit('SignalBatch', batch('unknown', 1, 2));
    hub.emit('SignalBatch', batch(hub.wireId(0), 1, 3));
    expect((await take(a, 1))[0]?.observations[0]?.ingestionSequence).toBe('3');
    expect((await take(b, 1))[0]?.observations[0]?.ingestionSequence).toBe('1');
    expect(await a.snapshot).toEqual([]);
  });

  it('generates a UUID subscription ID', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    expect(handle.subscriptionId).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
    expect(hub.wireId(0)).toBe(handle.subscriptionId);
  });

  it('passes delivery options through unchanged', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    await client.subscribeSignals({
      streams: [{ providerId: 'p.x', signalId: 's.y' }],
      delivery: 'latest',
      intervalMs: 250,
      qualityPolicy: 'validMeasurements',
      includeSnapshot: false,
    });
    expect(hub.invocations[0]?.args[0]).toMatchObject({
      delivery: 'latest',
      intervalMs: 250,
      qualityPolicy: 'validMeasurements',
      includeSnapshot: false,
      streams: [{ providerId: 'p.x', signalId: 's.y' }],
    });
  });

  it('counts batch sequence discontinuities', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    for (const sequence of [1, 2, 4, 5]) {
      hub.emit('SignalBatch', batch(handle.subscriptionId, sequence, sequence));
    }
    expect(handle.discontinuities).toBe(1);
  });
});

describe('rejection', () => {
  it('rejects with per-stream reasons and discards events buffered before the acknowledgement', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => {
      hub.emit('SignalBatch', batch(id, 1, 1));
      return ack(id, false);
    });
    const error = await client.subscribeSignals({ streams: [KEY] }).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavSubscriptionError);
    const subscriptionError = error as MoavSubscriptionError;
    expect(subscriptionError.code).toBe('UNKNOWN_STREAM');
    expect(subscriptionError.rejections).toHaveLength(1);
    expect(subscriptionError.rejections[0]?.stream).toEqual(KEY);
    expect(client.activeSubscriptionCount).toBe(0);
    expect(hub.invocations.some((i) => i.method === 'Unsubscribe')).toBe(false);
  });

  it('maps hub errors with a code prefix to MoavSubscriptionError', async () => {
    const { client, hub } = await connected();
    hub.onInvoke = () =>
      Promise.reject(
        new Error(
          "An unexpected error occurred invoking 'SubscribeSignals' on the server. HubException: DUPLICATE_SUBSCRIPTION: Subscription 'x' already exists on this connection.",
        ),
      );
    const error = (await client.subscribeSignals({ streams: [KEY] }).catch((e: unknown) => e)) as MoavSubscriptionError;
    expect(error).toBeInstanceOf(MoavSubscriptionError);
    expect(error.code).toBe('DUPLICATE_SUBSCRIPTION');
    expect(error.message).toContain('already exists');
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('parses hub error codes robustly', () => {
    expect(parseHubError(new Error('LIMIT_EXCEEDED: too many'))).toEqual({
      code: 'LIMIT_EXCEEDED',
      detail: 'too many',
    });
    expect(parseHubError(new Error('HubException: PROVIDER_UNAVAILABLE: No provider data is available.'))?.code).toBe(
      'PROVIDER_UNAVAILABLE',
    );
    expect(
      parseHubError(new Error('Invocation canceled due to the underlying connection being closed.')),
    ).toBeUndefined();
  });

  it('rejects a duplicate client-side subscription ID without invoking', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    await client.subscribeSignals({ streams: [KEY], subscriptionId: 'same', includeSnapshot: false });
    await expect(
      client.subscribeSignals({ streams: [KEY], subscriptionId: 'same', includeSnapshot: false }),
    ).rejects.toMatchObject({ code: 'DUPLICATE_SUBSCRIPTION' });
    expect(hub.subscribeRequests()).toHaveLength(1);
  });
});

describe('buffering and overflow', () => {
  it('drops the oldest batches beyond capacity under dropOldest', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, bufferCapacity: 2 });
    for (const sequence of [1, 2, 3, 4]) {
      hub.emit('SignalBatch', batch(handle.subscriptionId, sequence, sequence));
    }
    expect(handle.bufferedBatches).toBe(2);
    expect(handle.droppedBatches).toBe(2);
    expect((await take(handle, 2)).map((b) => b.batchSequence)).toEqual(['3', '4']);
  });

  it('applies the capacity to batches buffered before the acknowledgement', async () => {
    const { client, hub } = await connected(undefined, 1);
    onSubscribe(hub, (id) => {
      hub.emit('SignalBatch', batch(id, 1, 1));
      hub.emit('SignalBatch', batch(id, 2, 2));
      return ack(id);
    });
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    expect(handle.bufferCapacity).toBe(1);
    expect(handle.droppedBatches).toBe(1);
    expect((await take(handle, 1))[0]?.batchSequence).toBe('2');
  });

  it('faults the handle and releases the gateway subscription under the fault policy', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const handle = await client.subscribeSignals({
      streams: [KEY],
      includeSnapshot: false,
      bufferCapacity: 1,
      overflowPolicy: 'fault',
    });
    const errors: Error[] = [];
    handle.onError((e) => errors.push(e));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    // Start iterating only after the overflow: the iterator reports the fault.
    hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2));
    expect(handle.state).toBe('faulted');
    await expect(take(handle, 5)).rejects.toMatchObject({ code: 'BUFFER_OVERFLOW' });
    expect(errors).toHaveLength(1);
    await tick();
    expect(hub.invocations.filter((i) => i.method === 'Unsubscribe').map((i) => i.args[0])).toEqual([
      handle.subscriptionId,
    ]);
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('does not buffer while only callbacks consume, and hands the backlog to the first callback', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => {
      hub.emit('SignalBatch', batch(id, 1, 1));
      return ack(id);
    });
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const seen: string[] = [];
    const off = handle.onBatch((b) => seen.push(b.batchSequence));
    await tick();
    hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2));
    expect(seen).toEqual(['1', '2']);
    expect(handle.bufferedBatches).toBe(0);
    off();
    hub.emit('SignalBatch', batch(handle.subscriptionId, 3, 3));
    expect(seen).toEqual(['1', '2']);
  });

  it('delivers to callbacks and an iterator at the same time', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const seen: string[] = [];
    handle.onBatch((b) => seen.push(b.batchSequence));
    const iterated = take(handle, 2);
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2));
    expect((await iterated).map((b) => b.batchSequence)).toEqual(['1', '2']);
    expect(seen).toEqual(['1', '2']);
  });
});

describe('delivery gaps', () => {
  const gap = (subscriptionId: string, closed: boolean): DeliveryGap => ({
    gatewaySessionId: 'session-1',
    generation: '1',
    subscriptionId,
    subscriptionRevision: 1,
    afterBatchSequence: '2',
    lost: '9007199254740993',
    reason: 'queueOverflow',
    closed,
  });

  it.each(['rejection', 'failure'])('applies a closing gap after update %s', async (outcome) => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    onSubscribe(hub, (id) => {
      hub.emit('DeliveryGap', gap(id, true));
      if (outcome === 'failure') throw Error('invocation failed');
      return ack(id, false);
    });
    await expect(h.update({ streams: [KEY] })).rejects.toThrow();
    expect(h.state).toBe('faulted');
    expect((await h.closed).error).toBeInstanceOf(MoavDeliveryGapError);
    expect(h.deliveryGaps).toHaveLength(1);
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('ends the handle with MoavDeliveryGapError when the gateway closes the subscription', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const errors: Error[] = [];
    handle.onError((e) => errors.push(e));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    const iteration = take(handle, 10);
    hub.emit('DeliveryGap', gap(handle.subscriptionId, true));
    const error = await iteration.catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavDeliveryGapError);
    expect((error as MoavDeliveryGapError).code).toBe('DELIVERY_GAP');
    expect((error as MoavDeliveryGapError).gap.lost).toBe('9007199254740993');
    expect(handle.state).toBe('faulted');
    expect(errors).toEqual([error]);
    expect(await handle.closed).toEqual({ state: 'faulted', error });
    expect(client.activeSubscriptionCount).toBe(0);
    await handle.unsubscribe();
    expect(hub.invocations.some((i) => i.method === 'Unsubscribe')).toBe(false);
  });

  it('faults and releases on a non-closing gap', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    hub.emit('DeliveryGap', gap(handle.subscriptionId, false));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 3, 3));
    expect(handle.state).toBe('faulted');
    expect((await handle.closed).error).toBeInstanceOf(MoavProtocolError);
    expect(hub.invocations.filter((i) => i.method === 'Unsubscribe')).toHaveLength(1);
  });

  it('rejects the subscribe call when a closing gap arrives before the invocation result', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => {
      hub.emit('SubscriptionAck', ack(id));
      hub.emit('DeliveryGap', gap(id, true));
      return ack(id);
    });
    await expect(client.subscribeSignals({ streams: [KEY], includeSnapshot: false })).rejects.toBeInstanceOf(
      MoavDeliveryGapError,
    );
    expect(client.activeSubscriptionCount).toBe(0);
  });
});

describe('unsubscribe, abort and disposal', () => {
  it('unsubscribes idempotently and completes iteration', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const iteration = take(handle, 10);
    await Promise.all([handle.unsubscribe(), handle.unsubscribe(), handle.dispose()]);
    await expect(iteration).resolves.toEqual([]);
    expect(handle.state).toBe('closed');
    expect(await handle.closed).toEqual({ state: 'closed' });
    expect(hub.invocations.filter((i) => i.method === 'Unsubscribe')).toHaveLength(1);
    expect(client.activeSubscriptionCount).toBe(0);
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    expect(handle.bufferedBatches).toBe(0);
  });

  it('cancels a pending subscribe on abort and releases a late acceptance', async () => {
    const { client, hub } = await connected();
    let accept!: (value: SubscriptionAck) => void;
    let id = '';
    onSubscribe(hub, (subscriptionId) => {
      id = subscriptionId;
      return new Promise<SubscriptionAck>((resolve) => {
        accept = resolve;
      });
    });
    const controller = new AbortController();
    const pending = client.subscribeSignals({ streams: [KEY], signal: controller.signal });
    await tick();
    controller.abort();
    await expect(pending).rejects.toMatchObject({ name: 'AbortError' });
    accept(ack(id));
    await tick();
    expect(hub.invocations.filter((i) => i.method === 'Unsubscribe').map((i) => i.args[0])).toEqual([id]);
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('unsubscribes when the lifetime signal aborts after the acknowledgement', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const controller = new AbortController();
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, signal: controller.signal });
    controller.abort();
    await handle.closed;
    await tick();
    expect(handle.state).toBe('closed');
    expect(hub.invocations.filter((i) => i.method === 'Unsubscribe')).toHaveLength(1);
  });

  it('marks handles interrupted when the connection starts reconnecting', async () => {
    const { client, hub, fake } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    hub.simulateReconnecting();
    expect(handle.state).toBe('interrupted');
    expect(client.connectionState).toBe('reconnecting');
    expect(client.activeSubscriptionCount).toBe(1);
    fake.respond(json(catalogOf([{ id: KEY.signalId, valueType: 'int32' }])));
    hub.simulateReconnected();
    await client.connect();
    await tick();
    expect(handle.state).toBe('initializing');
    await handle.dispose();
  });

  it('fails a pending subscribe when the connection closes', async () => {
    const { client, hub } = await connected();
    let cancel!: (error: Error) => void;
    onSubscribe(
      hub,
      () =>
        new Promise<SubscriptionAck>((_, reject) => {
          cancel = reject;
        }),
    );
    const pending = client.subscribeSignals({ streams: [KEY] });
    await tick();
    hub.simulateClose(new Error('server went away'));
    // SignalR rejects outstanding invocations when the connection closes.
    cancel(new Error('Invocation canceled due to the underlying connection being closed.'));
    await expect(pending).rejects.toBeInstanceOf(MoavConnectionError);
    expect(client.connectionState).toBe('disconnected');
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('closes handles normally on disconnect and dispose stops the connection once', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => ack(id));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const iteration = take(handle, 10);
    await Promise.all([client.dispose(), client.dispose()]);
    await expect(iteration).resolves.toEqual([]);
    expect(handle.state).toBe('closed');
    expect(hub.stopCount).toBe(1);
    expect(client.connectionState).toBe('disposed');
    await handle.unsubscribe();
    expect(hub.invocations.some((i) => i.method === 'Unsubscribe')).toBe(false);
  });

  it('rejects the snapshot promise when the handle ends before SnapshotComplete', async () => {
    const { client, hub } = await connected();
    onSubscribe(hub, (id) => {
      hub.emit('Snapshot', snapshotChunk(id, 1));
      return ack(id);
    });
    const handle = await client.subscribeSignals({ streams: [KEY] });
    expect(handle.state).toBe('initializing');
    await handle.dispose();
    await expect(handle.snapshot).rejects.toBeInstanceOf(Error);
  });
});

it.each(['iterator', 'callback'])('discards obsolete %s backlog at replacement acknowledgement', async (consumer) => {
  const { client, hub } = await connected();
  onSubscribe(hub, (id) => ack(id));
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
  const id = h.subscriptionId;
  const other = { ...KEY, signalId: 'other' };
  hub.emit('SignalBatch', batch(id, 1, 1));
  const seen: SignalBatch[] = [];
  if (consumer === 'callback') h.onBatch((b) => seen.push(b));
  onSubscribe(hub, () => {
    const result = { ...ack(id), revision: 2 };
    hub.emit('SubscriptionAck', result);
    const complete = { ...snapshotComplete(id), subscriptionRevision: 2 };
    hub.emit('Snapshot', {
      ...complete,
      states: [{ ...other, freshness: 'unknown', evaluatedAt: '2026-01-01T10:00:00Z' }],
    });
    hub.emit('SnapshotComplete', complete);
    return result;
  });
  await h.update({ streams: [other] });
  await h.snapshot;
  const next = { ...batch(id, 1, 11), subscriptionRevision: 2, observations: [{ ...observation(11), ...other }] };
  hub.emit('SignalBatch', next);
  if (consumer === 'iterator') seen.push(...(await take(h, 1)));
  expect(seen.map((b) => b.subscriptionRevision)).toEqual([2]);
  expect(h.droppedBatches).toBe(1);
});
it('counts a missing first batch independently of ingestion sequence', async () => {
  const { client, hub } = await connected();
  onSubscribe(hub, (id) => ack(id));
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
  hub.emit('SignalBatch', batch(h.subscriptionId, 3, 1));
  expect(h.discontinuities).toBe(1);
});
