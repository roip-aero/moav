import { afterEach, expect, it, vi } from 'vitest';
import { CommunicationClient, MoavProtocolError } from '../src/index.js';
import type { SignalBatch } from '../src/index.js';
import { FakeFetch, hubFactory, KEY, ack, batch, observation, catalogOf, byPath, systemInfo } from './helpers/fakes.js';

const clients: CommunicationClient[] = [];
afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose()));
  vi.useRealTimers();
});
const after = { lineage: 'store', token: '0' };
const through = { ...after, token: '1' };
const requested = { from: '2026-01-01T10:00:00Z', to: '2026-01-01T10:00:01Z' };
const second = { ...KEY, signalId: 'test.other' };
async function setup(scenario: string) {
  vi.useFakeTimers();
  vi.setSystemTime(new Date(requested.from));
  let restart = false,
    reads = 0,
    checks = 0;
  const fake = new FakeFetch().respond(
    byPath({
      'system/info': () =>
        Response.json(
          restart ? { ...systemInfo(), catalogRevision: 'rev-2', gatewaySessionId: 'session-2' } : systemInfo(),
        ),
      catalog: () =>
        Response.json(
          catalogOf(
            [KEY, second].map((k) => ({ id: k.signalId, valueType: 'int32' })),
            '1.0',
            restart ? 'rev-2' : 'rev-1',
          ),
        ),
      'history/availability': () =>
        Response.json({
          committedPosition:
            scenario === 'busy'
              ? { ...after, token: String(checks + 1) }
              : scenario === 'reset'
                ? { ...through, lineage: 'new' }
                : through,
          recordingLagMs: ++checks === 2 && scenario !== 'busy' ? 10 : 0,
          degraded: false,
          receiptCoverage: {
            requested: scenario === 'stale' ? { ...requested, to: '2026-01-01T10:00:00.050Z' } : requested,
            status: scenario === 'partial' ? 'partial' : 'complete',
            covered: [requested],
            gaps: [],
          },
        }),
      'history/recovery/query': () => {
        if (scenario === 'expired') return Response.json({ title: 'expired' }, { status: 410 });
        if (scenario === 'busy' && reads > 0) {
          const o = { ...observation(20), signalId: 'unrelated' };
          const position = { ...after, token: String(checks) };
          return Response.json({
            through: position,
            hasMore: false,
            items: [{ position, report: { ...o, schemaVersion: 1, data: {} }, signals: [o] }],
          });
        }
        const a =
          scenario === 'old' ? { ...observation(1), receivedTimestamp: '2025-12-31T10:00:00Z' } : observation(1);
        return Response.json({
          through,
          hasMore: false,
          items: reads++
            ? []
            : [
                {
                  position: through,
                  report: { ...a, schemaVersion: 1, data: { level: 1 } },
                  signals: [a, { ...a, ...second }],
                },
              ],
        });
      },
    }),
  );
  const { factory, hubs } = hubFactory();
  const client = new CommunicationClient({ baseUrl: 'http://test', fetch: fake.fetch, hubConnectionFactory: factory });
  clients.push(client);
  await client.connect();
  const hub = hubs[0];
  if (!hub) throw Error();
  const snapshots: boolean[] = [];
  let current = '';
  hub.onInvoke = async (_, method, args) => {
    if (method === 'Unsubscribe') return true;
    const { subscriptionId: id, includeSnapshot } = args[0] as { subscriptionId: string; includeSnapshot: boolean };
    if (!restart) return ack(id);
    current = id;
    snapshots.push(includeSnapshot);
    const result = { ...ack(id), gatewaySessionId: 'session-2' };
    hub.emit('SubscriptionAck', result);
    if (!includeSnapshot) {
      for (const i of [1, 2]) {
        const b = batch(id, i, i);
        hub.emit('SignalBatch', {
          ...b,
          gatewaySessionId: 'session-2',
          observations: b.observations.map((o) => ({ ...o, gatewaySessionId: 'session-2', catalogRevision: 'rev-2' })),
        });
      }
    }
    return result;
  };
  const reconnect = async () => {
    hub.simulateReconnecting();
    restart = true;
    await vi.advanceTimersByTimeAsync(scenario === 'timeout' ? 2000 : 100);
    hub.simulateReconnected();
    await client.connect();
    await vi.advanceTimersByTimeAsync(0);
  };
  return {
    client,
    reconnect,
    snapshots,
    checks: () => checks,
    complete: (withState = true) => {
      if (withState)
        hub.emit('Snapshot', {
          subscriptionId: current,
          subscriptionRevision: 1,
          generation: '1',
          gatewaySessionId: 'session-2',
          boundarySequence: '10',
          states: [{ ...KEY, freshness: 'unknown', evaluatedAt: requested.to }],
        });
      hub.emit('SnapshotComplete', {
        subscriptionId: current,
        subscriptionRevision: 1,
        generation: '1',
        gatewaySessionId: 'session-2',
        boundarySequence: '10',
      });
    },
  };
}
const recovery = { mode: 'historicalBackfill', durationMs: 1000, after } as const;
it('rechecks lag across runtime restart and merges live overlap by parent and signal', async () => {
  const { client, reconnect, checks } = await setup('retained');
  const h = await client.subscribeSignals({ streams: [KEY, second], includeSnapshot: false, recovery });
  const seen: SignalBatch[] = [];
  h.onBatch((b) => {
    expect(h.checkpoint).toEqual(b.recovered ? after : through);
    seen.push(b);
  });
  await reconnect();
  expect(h.state).toBe('recovering');
  expect(seen.map((b) => b.observations.length)).toEqual([2]);
  await vi.advanceTimersByTimeAsync(60);
  expect(checks()).toBe(3);
  expect(h.state).toBe('live');
  expect(seen[0]).toMatchObject({ recovered: true, position: through });
  expect(seen.flatMap((b) => b.observations.map((o) => o.observationRef))).toEqual(['ref-1', 'ref-1', 'ref-2']);
  expect(h.checkpoint).toEqual(through);
});
it.each(['partial', 'reset', 'expired', 'timeout'])('discloses %s and requests a fresh snapshot', async (scenario) => {
  const { client, reconnect, snapshots } = await setup(scenario);
  const h = await client.subscribeSignals({ streams: [KEY], recovery });
  await reconnect();
  expect(snapshots).toEqual([false, true]);
  expect(h.recoveryError).toBeInstanceOf(Error);
  expect(h.state).toBe('initializing');
});
it('isolates removed, disposed, overflowing, live-only and snapshot handles', async () => {
  const { client, reconnect, snapshots } = await setup('overflow');
  const gone = await client.subscribeSignals({ streams: [{ ...KEY, signalId: 'gone' }] });
  const removed = await client.subscribeSignals({ streams: [KEY] });
  await removed.dispose();
  const full = await client.subscribeSignals({ streams: [KEY], recovery, bufferCapacity: 1 });
  const live = await client.subscribeSignals({ streams: [KEY], recovery: 'liveOnly' });
  const normal = await client.subscribeSignals({ streams: [KEY] });
  await reconnect();
  expect(gone.state).toBe('faulted');
  expect(full.recoveryError).toMatchObject({ code: 'BUFFER_OVERFLOW' });
  expect(live.state).toBe('live');
  expect(normal.state).toBe('initializing');
  expect(snapshots).toEqual([false, false, true]);
});
it('limits all history requests to four and aborts waiting and active calls independently', async () => {
  const fake = new FakeFetch().respond(() => new Promise<Response>(() => {}));
  const client = new CommunicationClient({ baseUrl: 'http://test', fetch: fake.fetch });
  clients.push(client);
  const controllers = Array.from({ length: 6 }, () => new AbortController());
  const calls = controllers.map(({ signal }) =>
    client.history.availability(undefined, { signal }).catch((e: unknown) => e),
  );
  await Promise.resolve();
  expect(fake.requests).toHaveLength(4);
  controllers[4]?.abort('queued');
  expect(await calls[4]).toBe('queued');
  controllers[0]?.abort('active');
  expect(await calls[0]).toBe('active');
  expect(fake.requests[0]?.signal?.aborted).toBe(true);
  expect(fake.requests).toHaveLength(5);
  await client.dispose();
  await Promise.all(calls);
});
it.each(['csv', 'zip'] as const)('streams %s before detecting truncation', async (format) => {
  const client = new CommunicationClient({
    baseUrl: 'http://test',
    fetch: async () =>
      new Response('partial', { headers: { 'content-type': format === 'csv' ? 'text/csv' : 'application/zip' } }),
  });
  clients.push(client);
  const chunks = client.history.export({ ...requested, streams: [KEY], format });
  expect((await chunks.next()).done).toBe(false);
  await expect(chunks.next()).rejects.toBeInstanceOf(MoavProtocolError);
});
it('cancels a lagging scan when the handle is disposed and never restores it again', async () => {
  const { client, reconnect, checks, snapshots } = await setup('retained');
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  await reconnect();
  expect(h.state).toBe('recovering');
  await h.dispose();
  await vi.advanceTimersByTimeAsync(2000);
  await reconnect();
  expect(checks()).toBe(2);
  expect(snapshots).toEqual([false]);
  expect(h.bufferedBatches).toBe(0);
  expect(client.activeSubscriptionCount).toBe(0);
});
it('uses a replacement lineage only after the new snapshot completes', async () => {
  const { client, reconnect, complete } = await setup('reset');
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  await reconnect();
  expect(h.checkpoint).toEqual(after);
  complete();
  await h.snapshot;
  expect(h.checkpoint).toEqual({ ...through, lineage: 'new' });
});

it('keeps checkpoint validation bounded across 1024 recovery pages', async () => {
  let n = 0,
    peak = 0;
  const client = new CommunicationClient({
    baseUrl: 'http://test',
    fetch: async () => {
      const report = { ...observation(++n), schemaVersion: 1, data: {} };
      return Response.json({
        through: { ...after, token: 'page-1024' },
        hasMore: n < 1024,
        items: [{ position: { ...after, token: 'page-' + n }, report, signals: [] }],
      });
    },
  });
  clients.push(client);
  // Measure retained checkpoint entries directly, independent of GC timing.
  const add = Set.prototype.add;
  const spy = vi.spyOn(Set.prototype, 'add').mockImplementation(function (this: Set<unknown>, value: unknown) {
    const result = add.call(this, value);
    if (typeof value === 'string' && value.startsWith('page-')) peak = Math.max(peak, this.size);
    return result;
  });
  try {
    for await (const page of client.history.recoveryPages({ after, limit: 1 })) expect(page.items).toHaveLength(1);
  } finally {
    spy.mockRestore();
  }
  expect(n).toBe(1024);
  expect(peak).toBeLessThanOrEqual(2);
});

it('hands off after two fixed boundaries while unrelated commits continue', async () => {
  const { client, reconnect, checks } = await setup('busy');
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  await reconnect();
  await vi.advanceTimersByTimeAsync(1100);
  expect(h.state).toBe('live');
  expect(checks()).toBe(2);
  expect(h.checkpoint).toEqual({ ...after, token: '2' });
  expect(h.bufferedBatches).toBe(2);
});
it.each(['old', 'stale'])('rejects %s history before advancing the checkpoint', async (scenario) => {
  const { client, reconnect, snapshots } = await setup(scenario);
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  await reconnect();
  await vi.advanceTimersByTimeAsync(100);
  expect(h.recoveryError).toMatchObject({ code: 'INCOMPLETE_RECOVERY' });
  expect(h.checkpoint).toEqual(after);
  expect(snapshots).toEqual([false, true]);
});

it('rejects an incomplete replacement lineage snapshot before installing its checkpoint', async () => {
  const { client, reconnect, complete } = await setup('reset');
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  await reconnect();
  complete(false);
  await expect(h.snapshot).rejects.toBeInstanceOf(MoavProtocolError);
  expect(h.checkpoint).toEqual(after);
});
