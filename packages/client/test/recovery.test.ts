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
interface Subscribe {
  subscriptionId: string;
  includeSnapshot: boolean;
  streams: (typeof KEY)[];
}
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
          recordingLagMs: scenario === 'lagging' || (++checks === 1 && scenario === 'retained') ? 10 : 0,
          degraded: scenario === 'lagging',
          receiptCoverage: {
            requested: scenario === 'stale' ? { ...requested, to: '2026-01-01T10:00:00.050Z' } : requested,
            status:
              scenario === 'partial'
                ? 'partial'
                : scenario === 'unknown' || (scenario === 'pending' && checks < 4)
                  ? 'unknown'
                  : 'complete',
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
  // Indexes of restore invocations whose requested snapshot the fake gateway sends at once.
  const answered = new Set<number>();
  hub.onInvoke = async (_, method, args) => {
    if (method === 'Unsubscribe') return true;
    const { subscriptionId: id, includeSnapshot, streams } = args[0] as Subscribe;
    if (!restart) return ack(id);
    current = id;
    snapshots.push(includeSnapshot);
    const result = { ...ack(id), gatewaySessionId: 'session-2' };
    hub.emit('SubscriptionAck', result);
    if (includeSnapshot && answered.has(snapshots.length - 1)) {
      const envelope = {
        subscriptionId: id,
        subscriptionRevision: 1,
        generation: '1',
        gatewaySessionId: 'session-2',
        boundarySequence: '10',
      };
      hub.emit('Snapshot', {
        ...envelope,
        states: streams.map((stream) => ({
          ...stream,
          latest: {
            ...observation(9),
            ...stream,
            gatewaySessionId: 'session-2',
            catalogRevision: 'rev-2',
          },
          freshness: 'fresh',
          evaluatedAt: requested.to,
        })),
      });
      hub.emit('SnapshotComplete', envelope);
    }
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
    answered,
    hub,
    checks: () => checks,
    ranges: () => fake.requests.map((r) => String(r.url)).filter((url) => url.includes('history/availability')),
    emit: (live: SignalBatch) => hub.emit('SignalBatch', live),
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
  expect(checks()).toBe(2);
  expect(h.state).toBe('live');
  expect(seen[0]).toMatchObject({ recovered: true, position: through });
  expect(seen.flatMap((b) => b.observations.map((o) => o.observationRef))).toEqual(['ref-1', 'ref-1', 'ref-2']);
  expect(h.checkpoint).toEqual(through);
});
it.each(['partial', 'reset', 'expired', 'timeout'])('discloses %s and requests a fresh snapshot', async (scenario) => {
  const { client, reconnect, snapshots, answered } = await setup(scenario);
  answered.add(0);
  const h = await client.subscribeSignals({ streams: [KEY], recovery });
  await reconnect();
  expect(snapshots).toEqual([true, true]);
  expect(h.recoveryError).toBeInstanceOf(Error);
  expect(h.state).toBe('initializing');
});
it('isolates removed, disposed, overflowing, live-only and snapshot handles', async () => {
  const { client, reconnect, snapshots } = await setup('overflow');
  const gone = await client.subscribeSignals({ streams: [{ ...KEY, signalId: 'gone' }] });
  const removed = await client.subscribeSignals({ streams: [KEY] });
  await removed.dispose();
  const full = await client.subscribeSignals({ streams: [KEY], recovery, bufferCapacity: 1, includeSnapshot: false });
  const live = await client.subscribeSignals({ streams: [KEY], recovery: 'liveOnly' });
  const normal = await client.subscribeSignals({ streams: [KEY] });
  await reconnect();
  expect(gone.state).toBe('faulted');
  expect(full.recoveryError).toMatchObject({ code: 'BUFFER_OVERFLOW' });
  expect(live.state).toBe('live');
  expect(normal.state).toBe('initializing');
  expect(snapshots).toEqual([false, false, true]);
});
it('leaves the requested snapshot populated with current state after a backfill', async () => {
  const { client, reconnect, snapshots, answered, hub, checks } = await setup('pending');
  answered.add(0);
  const h = await client.subscribeSignals({ streams: [KEY, second], recovery });
  const seen: SignalBatch[] = [];
  h.onBatch((b) => seen.push(b));
  await reconnect();
  expect(h.state).toBe('recovering');
  // Completing the snapshot mid-scan must neither end the outage nor move the checkpoint.
  expect(h.checkpoint).toEqual(after);
  const live = batch(hub.wireId(1), 1, 11);
  hub.emit('SignalBatch', {
    ...live,
    gatewaySessionId: 'session-2',
    observations: live.observations.map((o) => ({ ...o, gatewaySessionId: 'session-2', catalogRevision: 'rev-2' })),
  });
  expect(seen).toEqual([]);
  await vi.advanceTimersByTimeAsync(400);
  expect(checks()).toBe(5);
  expect(h.recoveryError).toBeUndefined();
  expect(h.state).toBe('live');
  expect(snapshots).toEqual([true]);
  expect((await h.snapshot).map((s) => s.latest?.value)).toEqual([9, 9]);
  expect(seen.flatMap((b) => b.observations.map((o) => o.observationRef))).toEqual(['ref-1', 'ref-1', 'ref-11']);
});
it('skips previous values on a live-only restore', async () => {
  const { client, reconnect, snapshots, ranges } = await setup('retained');
  const h = await client.subscribeSignals({ streams: [KEY], recovery: 'liveOnly' });
  await reconnect();
  expect(snapshots).toEqual([false]);
  expect(await h.snapshot).toEqual([]);
  expect(ranges()).toEqual([]);
  expect(h.state).toBe('live');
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
  expect(checks()).toBe(1);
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
it('rejects coverage that does not reach the pinned end before advancing the checkpoint', async () => {
  const { client, reconnect, snapshots } = await setup('stale');
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  await reconnect();
  await vi.advanceTimersByTimeAsync(100);
  expect(h.recoveryError).toMatchObject({ code: 'INCOMPLETE_RECOVERY' });
  expect(h.checkpoint).toEqual(after);
  expect(snapshots).toEqual([false, true]);
});

it('skips a commit older than the window without failing recovery', async () => {
  const { client, reconnect, snapshots } = await setup('old');
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  const seen: SignalBatch[] = [];
  h.onBatch((b) => seen.push(b));
  await reconnect();
  expect(h.recoveryError).toBeUndefined();
  expect(h.state).toBe('live');
  expect(h.checkpoint).toEqual(through);
  expect(seen.some((b) => b.recovered)).toBe(false);
  expect(snapshots).toEqual([false]);
});

it('retries unknown coverage of the same pinned range until it is complete', async () => {
  const { client, reconnect, checks, snapshots, ranges } = await setup('pending');
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  await reconnect();
  expect(h.state).toBe('recovering');
  await vi.advanceTimersByTimeAsync(400);
  expect(h.recoveryError).toBeUndefined();
  expect(h.state).toBe('live');
  expect(checks()).toBe(5);
  expect(new Set(ranges()).size).toBe(1);
  expect(snapshots).toEqual([false]);
});

it('gives up on persistently unknown coverage only at the recovery deadline', async () => {
  const { client, reconnect, checks, snapshots } = await setup('unknown');
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  await reconnect();
  await vi.advanceTimersByTimeAsync(800);
  expect(h.state).toBe('recovering');
  await vi.advanceTimersByTimeAsync(300);
  expect(h.recoveryError).toMatchObject({ code: 'INCOMPLETE_RECOVERY', message: 'Recovery timed out' });
  expect(checks()).toBeGreaterThan(2);
  expect(snapshots).toEqual([false, true]);
});

it('completes on covered history despite permanent lag and a degraded recorder', async () => {
  const { client, reconnect, snapshots } = await setup('lagging');
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  await reconnect();
  await vi.advanceTimersByTimeAsync(100);
  expect(h.recoveryError).toBeUndefined();
  expect(h.state).toBe('live');
  expect(snapshots).toEqual([false]);
});

it('starts the range at the last delivered gateway receipt when the client clock is ahead', async () => {
  const { client, reconnect, emit, ranges } = await setup('retained');
  vi.setSystemTime(new Date(Date.parse(requested.from) + 5000));
  const h = await client.subscribeSignals({
    streams: [KEY],
    includeSnapshot: false,
    recovery: { ...recovery, durationMs: 60000 },
  });
  emit(batch(h.subscriptionId, 1, 1));
  await reconnect();
  expect(new URL(ranges()[0] ?? '').searchParams.get('from')).toBe('2026-01-01T10:00:00.010Z');
});

it('rejects an incomplete replacement lineage snapshot before installing its checkpoint', async () => {
  const { client, reconnect, complete } = await setup('reset');
  const h = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, recovery });
  await reconnect();
  complete(false);
  await expect(h.snapshot).rejects.toBeInstanceOf(MoavProtocolError);
  expect(h.checkpoint).toEqual(after);
});
