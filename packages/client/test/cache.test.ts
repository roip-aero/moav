import { parity } from './parity.js';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { CommunicationClient } from '../src/index.js';
import type { CommunicationClientOptions, SignalBatch, SignalObservation, StreamKey } from '../src/index.js';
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
} from './helpers/fakes.js';
import { repoRoot } from './helpers/gateway.js';

interface Provenance {
  name: string;
  connected: boolean;
  restored: boolean;
  recovered: boolean;
  origin: string;
  stale: boolean;
}
const fixture = JSON.parse(readFileSync(join(repoRoot, 'contracts/fixtures/sdk-parity/v1/cases.json'), 'utf8')) as {
  cacheProvenance: Provenance[];
};

const OTHER: StreamKey = { ...KEY, signalId: 'test.other' };
const SOURCE2: StreamKey = { ...KEY, providerId: 'test.second' };
const clients: CommunicationClient[] = [];
afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose()));
  vi.useRealTimers();
});

async function setup(options: Partial<CommunicationClientOptions> = { cache: { capacity: 8 } }) {
  const fake = new FakeFetch().respond(
    byPath({
      'system/info': json(systemInfo()),
      catalog: json(
        catalogOf([
          { id: KEY.signalId, valueType: 'int32' },
          { id: OTHER.signalId, valueType: 'int32' },
          { id: KEY.signalId, valueType: 'int32', providerId: 'test.second' },
        ]),
      ),
      'current/signals/query': json({
        gatewaySessionId: 'session-1',
        catalogRevision: 'rev-1',
        items: [{ ...KEY, latest: observation(99), freshness: 'fresh', evaluatedAt: '2026-01-01T10:00:00Z' }],
      }),
    }),
  );
  const { factory, hubs } = hubFactory();
  const client = new CommunicationClient({
    baseUrl: 'http://test',
    fetch: fake.fetch,
    hubConnectionFactory: factory,
    ...options,
  });
  clients.push(client);
  await client.connect();
  const hub = hubs[0];
  if (!hub) throw new Error('no hub');
  hub.onInvoke = (_, method, args) =>
    Promise.resolve(method === 'Unsubscribe' ? true : ack((args[0] as { subscriptionId: string }).subscriptionId));
  const subscribe = async (...streams: StreamKey[]) => {
    const handle = await client.subscribeSignals({ streams, includeSnapshot: false });
    const id = hub.wireId(hub.subscribeRequests().length - 1);
    let sequence = 0;
    const emit = (...observations: SignalObservation[]) =>
      hub.emit('SignalBatch', { ...batch(id, ++sequence), observations } satisfies SignalBatch);
    return { handle, emit, id };
  };
  return { client, hub, subscribe, fake };
}

const of = (key: StreamKey, sequence: number, extra: Partial<SignalObservation> = {}): SignalObservation => ({
  ...observation(sequence),
  ...key,
  ...extra,
});

describe('subscribed cache', () => {
  it('is off unless configured and rejects an unbounded capacity', async () => {
    const { client } = await setup({});
    expect(client.cache).toBeUndefined();
    for (const capacity of [0, 1.5, Infinity]) {
      expect(() => new CommunicationClient({ baseUrl: 'http://test', cache: { capacity } })).toThrow(RangeError);
    }
  });

  it('follows the shared provenance cases', async () => {
    for (const expected of fixture.cacheProvenance) {
      const { client, hub, subscribe } = await setup();
      const { handle, emit } = await subscribe(KEY);
      const restoredFrom = { gatewaySessionId: 'old', ingestionSequence: '1' };
      if (expected.recovered) {
        const value = of(KEY, 1);
        hub.emit('SignalBatch', { ...batch(hub.wireId(), 1), recovered: true, observations: [value] });
      } else {
        emit(of(KEY, 1, expected.restored ? { restoredFrom } : {}));
      }
      if (!expected.connected) hub.simulateReconnecting();
      expect(client.cache?.getSignal(KEY), expected.name).toMatchObject({
        origin: expected.origin,
        stale: expected.stale,
      });
      await handle.dispose();
    }
  });

  it('holds only subscribed streams and releases them with the last owner', async () => {
    const { client, subscribe } = await setup();
    const first = await subscribe(KEY, OTHER);
    const second = await subscribe(KEY);
    first.emit(of(KEY, 1), of(OTHER, 2));
    second.emit(of(KEY, 1));
    expect(client.cache?.size).toBe(2);
    await first.handle.dispose();
    expect(client.cache?.getSignal(OTHER)).toBeUndefined();
    expect(client.cache?.getSignal(KEY)?.observation.ingestionSequence).toBe('1');
    await second.handle.dispose();
    expect(client.cache?.size).toBe(0);
  });

  it.each(parity.flags)('delivers %s without replacing current state', async (flag) => {
    const { client, subscribe } = await setup();
    const { handle, emit } = await subscribe(KEY);
    const seen: SignalObservation[] = [];
    handle.onBatch((b) => seen.push(...b.observations));
    emit(of(KEY, 100), of(KEY, 101, { flags: [flag] }));
    expect(seen).toHaveLength(2);
    expect(client.cache?.getSignal(KEY)?.observation.ingestionSequence).toBe('100');
  });

  it('keeps the newest value and evicts the least recently updated stream', async () => {
    const { client, subscribe } = await setup({ cache: { capacity: 2 } });
    const all = await subscribe(KEY, OTHER, SOURCE2);
    all.emit(of(KEY, 2), of(OTHER, 3));
    all.emit(of(KEY, 1));
    expect(client.cache?.getSignal(KEY)?.observation.ingestionSequence).toBe('2');
    all.emit(of(KEY, 4));
    client.cache?.getSignal(OTHER); // Reading does not change the order.
    all.emit(of(SOURCE2, 5));
    expect(client.cache?.getSignal(OTHER)).toBeUndefined();
    expect(client.cache?.getSignal(KEY)?.observation.ingestionSequence).toBe('4');
    expect(client.cache?.getSignal(SOURCE2)?.observation.providerId).toBe('test.second');
  });

  it('takes current state from snapshots, per client, and never answers authoritative reads', async () => {
    const one = await setup();
    const two = await setup();
    const handle = await one.client.subscribeSignals({ streams: [KEY] });
    one.hub.emit('Snapshot', snapshotChunk(one.hub.wireId(), 7));
    one.hub.emit('SnapshotComplete', snapshotComplete(one.hub.wireId()));
    await handle.snapshot;
    expect(one.client.cache?.getSignal(KEY)).toMatchObject({ observation: { value: 7 }, stale: false });
    expect(two.client.cache?.getSignal(KEY)).toBeUndefined();
    const current = await one.client.queryCurrentSignals([KEY]);
    expect(current.items[0]?.latest?.value).toBe(99);
    expect(one.client.cache?.getSignal(KEY)?.observation.value).toBe(7);
  });

  it('drops a value the authoritative snapshot no longer has, but not a newer one', async () => {
    const { client, hub, subscribe } = await setup();
    const first = await subscribe(KEY, OTHER);
    first.emit(of(KEY, 5), of(OTHER, 20));
    const second = await client.subscribeSignals({ streams: [KEY, OTHER] });
    const envelope = snapshotComplete(hub.wireId(1)); // Boundary 10.
    const empty = { freshness: 'neverReceived', evaluatedAt: '2026-01-01T10:00:00Z' };
    hub.emit('Snapshot', {
      ...envelope,
      states: [
        { ...KEY, ...empty },
        { ...OTHER, ...empty },
      ],
    });
    hub.emit('SnapshotComplete', envelope);
    await second.snapshot;
    expect(client.cache?.getSignal(KEY)).toBeUndefined();
    expect(client.cache?.getSignal(OTHER)?.observation.ingestionSequence).toBe('20');
  });

  it('reports stale values after disconnect until a new subscription refreshes them', async () => {
    const { client, subscribe } = await setup();
    const first = await subscribe(KEY);
    first.emit(of(KEY, 1));
    await client.disconnect();
    expect(client.cache?.getSignal(KEY)?.stale).toBe(true);
    await client.connect();
    expect(client.cache?.getSignal(KEY)?.stale).toBe(true);
    await first.handle.dispose();
    expect(client.cache?.size).toBe(0);
    await client.dispose();
    expect(client.cache?.size).toBe(0);
  });

  it('keeps shared stale state until the last disconnected owner releases it', async () => {
    const { client, subscribe } = await setup();
    const first = await subscribe(KEY);
    const second = await subscribe(KEY);
    first.emit(of(KEY, 1));
    await client.disconnect();
    await first.handle.dispose();
    expect(client.cache?.getSignal(KEY)?.stale).toBe(true);
    await second.handle.dispose();
    expect(client.cache?.size).toBe(0);
  });

  it('stays stale after a reconnect until the value is confirmed', async () => {
    const { client, hub } = await setup();
    const handle = await client.subscribeSignals({ streams: [KEY] });
    hub.emit('Snapshot', snapshotChunk(hub.wireId(), 7));
    hub.emit('SnapshotComplete', snapshotComplete(hub.wireId()));
    await handle.snapshot;
    hub.simulateReconnecting();
    hub.simulateReconnected();
    await client.connect();
    expect(client.cache?.getSignal(KEY)?.stale).toBe(true);
    await vi.waitFor(() => expect(hub.subscribeRequests()).toHaveLength(2));
    hub.emit('Snapshot', snapshotChunk(hub.wireId(1), 7));
    hub.emit('SnapshotComplete', snapshotComplete(hub.wireId(1)));
    await vi.waitFor(() => expect(client.cache?.getSignal(KEY)?.stale).toBe(false));
  });
});
