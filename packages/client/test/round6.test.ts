import { afterEach, describe, expect, it } from 'vitest';
import { CommunicationClient, MoavProtocolError } from '../src/index.js';
import type { SubscriptionAck } from '../src/index.js';
import {
  ack,
  batch,
  byPath,
  catalogOf,
  FakeFetch,
  hubFactory,
  json,
  KEY,
  observation,
  snapshotChunk,
  snapshotComplete,
  systemInfo,
  tick,
} from './helpers/fakes.js';
import type { FakeHub } from './helpers/fakes.js';

const clients: CommunicationClient[] = [];

afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose().catch(() => undefined)));
});

const requestedId = (args: unknown[]): string => (args[0] as { subscriptionId: string }).subscriptionId;
const unsubscribes = (hub: FakeHub): unknown[] =>
  hub.invocations.filter((i) => i.method === 'Unsubscribe').map((i) => i.args[0]);

async function connected(result: (id: string, hub: FakeHub) => SubscriptionAck = (id) => ack(id)) {
  const fake = new FakeFetch().respond(
    byPath({
      'system/info': json(systemInfo()),
      catalog: json(catalogOf([{ id: KEY.signalId, valueType: 'int32' }])),
    }),
  );
  const { factory, hubs } = hubFactory((hub) => {
    hub.onInvoke = (self, method, args) =>
      method === 'Unsubscribe' ? Promise.resolve(true) : Promise.resolve(result(requestedId(args), self));
  });
  const client = new CommunicationClient({
    baseUrl: 'http://gateway.test',
    fetch: fake.fetch,
    hubConnectionFactory: factory,
  });
  clients.push(client);
  await client.connect();
  return { client, hub: () => hubs[0] as FakeHub };
}

it.each(['before', 'after'])(
  'holds batches arriving %s acknowledgement until the snapshot is applied',
  async (timing) => {
    const { client, hub } = await connected((id, h) => {
      if (timing === 'before') h.emit('SignalBatch', batch(id, 1, 11));
      return ack(id);
    });
    const handle = await client.subscribeSignals({ streams: [KEY] });
    const id = handle.subscriptionId;
    const seen: unknown[] = [];
    void handle.snapshot.then((states) => seen.push(states[0]?.latest?.value));
    handle.onBatch((b) => seen.push(b.observations[0]?.value));
    const iterator = handle[Symbol.asyncIterator]();
    const read = iterator.next();
    if (timing === 'after') hub().emit('SignalBatch', batch(id, 1, 11));
    hub().emit('Snapshot', snapshotChunk(id, 10));
    await tick();
    expect(seen).toEqual([]);
    hub().emit('SnapshotComplete', snapshotComplete(id));
    expect((await read).value).toEqual(batch(id, 1, 11));
    expect(seen).toEqual([10, 11]);
  },
);

describe('snapshot boundary', () => {
  it.each(['latest', 'lastValid'])('rejects a snapshot with %s beyond the boundary', async (field) => {
    const { client, hub } = await connected();
    const handle = await client.subscribeSignals({ streams: [KEY] });
    const chunk = snapshotChunk(handle.subscriptionId, 10);
    hub().emit('Snapshot', { ...chunk, states: chunk.states.map((s) => ({ ...s, [field]: observation(11) })) });
    expect(handle.state).toBe('faulted');
    expect((await handle.closed).error).toBeInstanceOf(MoavProtocolError);
    expect(unsubscribes(hub())).toEqual([handle.subscriptionId]);
  });
  it.each([true, false])('rejects live observations at an empty snapshot boundary (early=%s)', async (early) => {
    const { client, hub } = await connected();
    const handle = await client.subscribeSignals({ streams: [KEY] });
    const id = handle.subscriptionId;
    const send = () => hub().emit('SignalBatch', batch(id, 1, 11, 10));
    if (early) send();
    hub().emit('Snapshot', {
      ...snapshotComplete(id),
      states: [{ ...KEY, freshness: 'unknown', evaluatedAt: '2026-01-01T10:00:00Z' }],
    });
    hub().emit('SnapshotComplete', snapshotComplete(id));
    await handle.snapshot;
    if (!early) send();
    await tick();
    expect(handle.state).toBe('faulted');
    expect((await handle.closed).error).toBeInstanceOf(MoavProtocolError);
    expect(unsubscribes(hub())).toEqual([id]);
  });
});

it.each([true, false])('drops malformed stale events before validation (early=%s)', async (early) => {
  const stale = (h: FakeHub, id: string) => {
    for (const identity of [{ generation: '2' }, { subscriptionRevision: 2 }, { gatewaySessionId: 'old' }]) {
      h.emit('SignalBatch', { ...batch(id, 1), ...identity, observations: [null] });
    }
  };
  const { client, hub } = await connected((id, h) => {
    if (early) stale(h, id);
    return ack(id);
  });
  const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
  if (!early) stale(hub(), handle.subscriptionId);
  expect(handle.state).toBe('live');
  expect(handle.staleEnvelopes).toBe(3);
  expect(unsubscribes(hub())).toEqual([]);
  const valid = batch(handle.subscriptionId, 1, 11);
  hub().emit('SignalBatch', valid);
  expect((await handle[Symbol.asyncIterator]().next()).value).toEqual(valid);
});

it('keeps the backlog when the callback is removed before its microtask', async () => {
  const { client, hub } = await connected();
  const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
  const send = (n: number) => hub().emit('SignalBatch', batch(handle.subscriptionId, n, n));
  const seen: string[] = [];
  send(1);
  const remove = handle.onBatch(() => seen.push('removed'));
  send(2);
  remove();
  await tick();
  send(3);
  handle.onBatch((b) => seen.push(b.batchSequence));
  await tick();
  send(4);
  expect(seen).toEqual(['1', '2', '3', '4']);
  expect(handle.bufferedBatches).toBe(0);
  expect(handle.droppedBatches).toBe(0);
});

it('distinguishes adjacent ingestion sequences above the safe integer range', async () => {
  const { client, hub } = await connected();
  const handle = await client.subscribeSignals({ streams: [KEY] });
  const id = handle.subscriptionId;
  hub().emit('Snapshot', { ...snapshotChunk(id, 10), boundarySequence: '9007199254740992' });
  hub().emit('SnapshotComplete', { ...snapshotComplete(id), boundarySequence: '9007199254740992' });
  await handle.snapshot;
  const next = { ...batch(id, 1), observations: [{ ...observation(1), ingestionSequence: '9007199254740993' }] };
  hub().emit('SignalBatch', next);
  expect((await handle[Symbol.asyncIterator]().next()).value).toEqual(next);
});

it('validates a matching staged payload on activation and releases exactly once', async () => {
  const { client, hub } = await connected((id, h) => {
    h.emit('SignalBatch', { ...batch(id, 1), observations: [null] });
    return ack(id);
  });
  await expect(client.subscribeSignals({ streams: [KEY], subscriptionId: 'staged' })).rejects.toBeInstanceOf(
    MoavProtocolError,
  );
  expect(unsubscribes(hub())).toEqual([hub().wireId(0)]);
});
