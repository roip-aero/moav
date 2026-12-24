// Regression tests for the T-09 final data-correctness findings: separate callback/iterator backlogs, per-iterator
// ownership, snapshot boundary consistency, and REST nested gateway sessions.
import { afterEach, describe, expect, it } from 'vitest';
import { CommunicationClient, MoavProtocolError } from '../src/index.js';
import type { CurrentSignalState, SignalBatch, SignalSubscription, SubscriptionAck } from '../src/index.js';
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

async function live(includeSnapshot = false): Promise<{ handle: SignalSubscription; hub: FakeHub }> {
  const { client, hub } = await connected();
  const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot });
  return { handle, hub: hub() };
}

const seq = (batches: SignalBatch[]): string[] => batches.map((b) => b.batchSequence);

describe('callback and iterator backlogs are separate', () => {
  it('never replays a batch callbacks already received when an iterator exits and a callback re-registers', async () => {
    const { handle, hub } = await live();
    const first: SignalBatch[] = [];
    const removeFirst = handle.onBatch((b) => first.push(b));
    const iterator = handle[Symbol.asyncIterator]();
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2));
    expect(seq(first)).toEqual(['1', '2']);
    expect((await iterator.next()).value?.batchSequence).toBe('1');
    await iterator.return?.();
    removeFirst();

    const second: SignalBatch[] = [];
    handle.onBatch((b) => second.push(b));
    await tick();
    expect(second).toEqual([]);
    hub.emit('SignalBatch', batch(handle.subscriptionId, 3, 3));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 4, 4));
    await tick();
    expect(seq(second)).toEqual(['3', '4']);
  });

  it('never hands callbacks an older batch after a newer one', async () => {
    const { handle, hub } = await live();
    const iterator = handle[Symbol.asyncIterator]();
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1)); // iterator only, unread
    const seen: SignalBatch[] = [];
    const remove = handle.onBatch((b) => seen.push(b));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2)); // iterator and callbacks
    await tick();
    expect(seq(seen)).toEqual(['2']);
    await iterator.return?.();
    remove();
    const later: SignalBatch[] = [];
    handle.onBatch((b) => later.push(b));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 3, 3));
    await tick();
    expect(seq(later)).toEqual(['3']);
  });

  it('still hands a first callback the backlog no consumer has seen', async () => {
    const { handle, hub } = await live();
    const iterator = handle[Symbol.asyncIterator]();
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2));
    await iterator.return?.();
    const seen: SignalBatch[] = [];
    handle.onBatch((b) => seen.push(b));
    await tick();
    expect(seq(seen)).toEqual(['1', '2']);
  });
});

describe('iterators are owned individually', () => {
  it('keeps a returned iterator inert after a new iterator starts', async () => {
    const { handle, hub } = await live();
    const old = handle[Symbol.asyncIterator]();
    await old.return?.();
    const current = handle[Symbol.asyncIterator]();

    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    // The old iterator neither consumes the queue nor reports data.
    await expect(old.next()).resolves.toEqual({ done: true, value: undefined });
    expect(handle.bufferedBatches).toBe(1);
    expect((await current.next()).value?.batchSequence).toBe('1');

    // A repeated return() on the old iterator does not settle the new iterator's pending read.
    let settled = false;
    const pending = current.next().then((r) => {
      settled = true;
      return r;
    });
    await old.return?.();
    await tick();
    expect(settled).toBe(false);
    hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2));
    expect((await pending).value?.batchSequence).toBe('2');
  });

  it('a returned iterator settles only its own pending read', async () => {
    const { handle } = await live();
    const iterator = handle[Symbol.asyncIterator]();
    const pending = iterator.next();
    await iterator.return?.();
    await expect(pending).resolves.toEqual({ done: true, value: undefined });
    expect(handle.state).toBe('live');
  });

  it('reports an abnormal end to every iterator, once each', async () => {
    const { handle, hub } = await live();
    const first = handle[Symbol.asyncIterator]();
    hub.simulateClose(new Error('transport closed'));
    await expect(first.next()).rejects.toThrow();
    await expect(first.next()).resolves.toMatchObject({ done: true });
    const second = handle[Symbol.asyncIterator]();
    await expect(second.next()).rejects.toThrow();
    await expect(second.next()).resolves.toMatchObject({ done: true });
  });
});

describe('snapshot boundary consistency', () => {
  const at = (boundary: string) => (id: string) => ({ ...snapshotChunk(id, 1), boundarySequence: boundary });

  it.each(['within', 'across'])('rejects duplicate states %s chunks', async (mode) => {
    const { handle, hub } = await live(true);
    const chunk = at('10')(handle.subscriptionId);
    if (mode === 'across') hub.emit('Snapshot', chunk);
    hub.emit('Snapshot', mode === 'across' ? chunk : { ...chunk, states: [...chunk.states, ...chunk.states] });
    expect(handle.state).toBe('faulted');
    await expect(handle.snapshot).rejects.toBeInstanceOf(MoavProtocolError);
    expect(unsubscribes(hub)).toEqual([handle.subscriptionId]);
  });

  it('faults and releases on a chunk from another boundary', async () => {
    const { handle, hub } = await live(true);
    hub.emit('Snapshot', at('10')(handle.subscriptionId));
    hub.emit('Snapshot', at('11')(handle.subscriptionId));
    expect(handle.state).toBe('faulted');
    const { error } = await handle.closed;
    expect(error).toBeInstanceOf(MoavProtocolError);
    expect((error as MoavProtocolError).path).toBe('$.boundarySequence');
    expect((error as MoavProtocolError).context).toBe('Snapshot');
    await expect(handle.snapshot).rejects.toBeInstanceOf(MoavProtocolError);
    await tick();
    expect(unsubscribes(hub)).toEqual([handle.subscriptionId]);
  });

  it('faults and releases on a completion from another boundary', async () => {
    const { handle, hub } = await live(true);
    hub.emit('Snapshot', at('10')(handle.subscriptionId));
    hub.emit('SnapshotComplete', { ...snapshotComplete(handle.subscriptionId), boundarySequence: '9' });
    expect(handle.state).toBe('faulted');
    const { error } = await handle.closed;
    expect((error as MoavProtocolError).context).toBe('SnapshotComplete');
    await expect(handle.snapshot).rejects.toBeInstanceOf(MoavProtocolError);
    await tick();
    expect(unsubscribes(hub)).toEqual([handle.subscriptionId]);
  });

  it('checks staged pre-acknowledgement chunks on activation', async () => {
    const { client, hub } = await connected((id, self) => {
      self.emit('Snapshot', at('10')(id));
      self.emit('Snapshot', at('12')(id));
      return ack(id);
    });
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toBeInstanceOf(MoavProtocolError);
    await tick();
    expect(unsubscribes(hub())).toHaveLength(1);
  });
});

describe('REST current state belongs to the response session', () => {
  function body(field: 'latest' | 'lastValid'): string {
    const state: CurrentSignalState = {
      providerId: KEY.providerId,
      entityId: KEY.entityId,
      signalId: KEY.signalId,
      latest: observation(1, 5),
      lastValid: observation(1, 5),
      freshness: 'fresh',
      evaluatedAt: '2026-01-01T10:00:01.0000000Z',
    };
    const foreign = { ...state, [field]: { ...observation(1, 5), gatewaySessionId: 'session-0' } };
    return JSON.stringify({ gatewaySessionId: 'session-1', catalogRevision: 'rev-1', items: [foreign] });
  }

  it.each(['latest', 'lastValid'] as const)('rejects a %s observation from another gateway session', async (field) => {
    const fake = new FakeFetch().respond(
      byPath({
        catalog: json(catalogOf([{ id: KEY.signalId, valueType: 'int32' }])),
        'current/signals/query': () =>
          new Response(body(field), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      }),
    );
    const client = new CommunicationClient({ baseUrl: 'http://gateway.test', fetch: fake.fetch });
    clients.push(client);
    const error = await client.queryCurrentSignals([KEY]).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavProtocolError);
    expect((error as MoavProtocolError).path).toBe(`$.items[0].${field}.gatewaySessionId`);
  });
});
