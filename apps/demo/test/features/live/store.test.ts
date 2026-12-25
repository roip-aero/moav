import { MoavApiError, MoavDeliveryGapError } from '@moav/client';
import type { CatalogManifest, ReportObservation, StreamKey } from '@moav/client';
import type * as Sdk from '@moav/client';
import { createPinia, setActivePinia } from 'pinia';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { watch } from 'vue';
import { reportSelectionId, signalSelectionId } from '../../../src/features/live/selection';
import { useMoavStore } from '../../../src/features/live/store';
import { useInvestigationStore } from '../../../src/stores/investigation';
import { useSessionStore } from '../../../src/stores/session';
import { useTimelineStore } from '../../../src/stores/timeline';
import { CATALOG, observation, signal } from '../../catalog-fixture';
import { FakeClient } from './fake-client';
import type { FakeHandle } from './fake-client';

// Only CommunicationClient is replaced; error classes and helpers are real.
vi.mock('@moav/client', async (importOriginal) => ({
  ...(await importOriginal<typeof Sdk>()),
  CommunicationClient: (await import('./fake-client')).FakeClient,
}));

const DEPTH: StreamKey = { providerId: 'p.one', entityId: 'e1', signalId: 'depth' };
const SPEED: StreamKey = { providerId: 'p.two', signalId: 'speed' };
const REPORT = { providerId: 'p.two', reportId: 'p.two.report' };
const DEPTH_ID = signalSelectionId(DEPTH);
const START = Date.parse('2026-03-01T12:00:00Z');

const stored = new Map<string, string>();

let sequence = 0;
/** An observation received now, by the controlled clock. */
function now(key: StreamKey, value: number, extra: Parameters<typeof observation>[2] = {}) {
  const at = new Date(Date.now()).toISOString();
  return observation(key, String(++sequence), { value, receivedTimestamp: at, sourceTimestamp: at, ...extra });
}

const advance = (ms: number): Promise<unknown> => vi.advanceTimersByTimeAsync(ms);

async function open(options: { catalog?: CatalogManifest } = {}) {
  FakeClient.catalog = options.catalog ?? CATALOG;
  const session = useSessionStore();
  const store = useMoavStore();
  store.activate();
  await session.start({ baseUrl: 'http://gateway.test' });
  await advance(250);
  const client = FakeClient.instances.at(-1) as FakeClient;
  return { session, store, client };
}

function handle(client: FakeClient, index = -1): FakeHandle {
  const found = client.handles.at(index);
  if (!found) throw new Error('no subscription');
  return found;
}

const state = (key: object, latest?: unknown) => ({ ...key, latest, freshness: 'fresh', evaluatedAt: '' });

function chartLines(store: ReturnType<typeof useMoavStore>): number[][] {
  return (store.data.charts[0]?.series[0]?.lines ?? []).map((line) => line.map((v) => v.y));
}

describe('live store', () => {
  beforeEach(() => {
    vi.useFakeTimers({ now: START });
    stored.clear();
    vi.stubGlobal('localStorage', {
      getItem: (key: string) => stored.get(key) ?? null,
      setItem: (key: string, value: string) => stored.set(key, value),
    });
    setActivePinia(createPinia());
    FakeClient.instances.length = 0;
    sequence = 0;
  });

  afterEach(async () => {
    await useMoavStore().deactivate();
    await useSessionStore().stop();
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it('shows the initial snapshot and then live batches', async () => {
    const { store, client } = await open();
    store.addSignal(DEPTH);
    await advance(250);
    expect(handle(client).options).toMatchObject({
      streams: [DEPTH],
      includeSnapshot: true,
      delivery: 'everyObservation',
      recovery: { mode: 'historicalBackfill', durationMs: 300_000 },
    });
    handle(client).resolveSnapshot([state(DEPTH, now(DEPTH, 4))]);
    await advance(250);
    expect(store.data.signals.get(DEPTH_ID)).toMatchObject({ status: 'live', origin: 'snapshot', freshness: 'fresh' });

    await advance(500);
    handle(client).emit([now(DEPTH, 5)]);
    await advance(250);
    expect(store.data.signals.get(DEPTH_ID)).toMatchObject({
      origin: 'live',
      updates: 2,
      delivery: 'everyObservation',
      latest: { value: 5, validity: 'valid', availability: 'present' },
    });
    expect(chartLines(store)).toEqual([[4, 5]]);
  });

  it('subscribes again by itself while the provider of a restarted gateway starts', async () => {
    const { store, client } = await open();
    store.addSignal(DEPTH);
    await advance(250);
    const starting = new MoavApiError(503, { code: 'PROVIDER_UNAVAILABLE' } as never);
    client.subscribeErrors.push(starting);
    handle(client).end({ state: 'faulted', error: starting });
    await advance(500);
    expect(store.data.signals.get(DEPTH_ID)).toMatchObject({ error: null });
    await advance(3000);
    expect(client.handles).toHaveLength(2);
    expect(handle(client).options.recovery).toMatchObject({ mode: 'historicalBackfill' });
    expect(store.data.signals.get(DEPTH_ID)?.status).toBe('live');
  });

  it('keeps publishing while the SDK subscribes a handle again', async () => {
    const { store, client } = await open();
    store.addSignal(DEPTH);
    await advance(250);
    const subscribed = handle(client);
    Object.defineProperty(subscribed, 'ack', {
      get: () => {
        throw new Error('The subscription has not been acknowledged yet.');
      },
    });
    subscribed.state = 'interrupted';
    await advance(250);
    expect(store.data.signals.get(DEPTH_ID)).toMatchObject({ status: 'interrupted', delivery: undefined });
  });

  it('computes freshness from the descriptor and draws silence as a break', async () => {
    const { store, client } = await open({
      catalog: {
        ...CATALOG,
        signals: CATALOG.signals.map((s) => (s.id === 'depth' ? { ...s, staleAfterMs: 2000 } : s)),
      },
    });
    store.addSignal(DEPTH);
    await advance(0);
    handle(client).emit([now(DEPTH, 1)]);
    await advance(3000);
    expect(store.data.signals.get(DEPTH_ID)?.freshness).toBe('stale');
    handle(client).emit([now(DEPTH, 2)]);
    await advance(250);
    expect(store.data.signals.get(DEPTH_ID)?.freshness).toBe('fresh');
    expect(chartLines(store)).toEqual([[1], [2]]);
  });

  it('selects at most 20 numeric streams and says why the 21st is refused', async () => {
    const many = Array.from({ length: 21 }, (_, i) => signal('p.two', `n${i}`, 'float64'));
    const { store, client } = await open({ catalog: { ...CATALOG, signals: [...CATALOG.signals, ...many] } });
    for (const s of many.slice(0, 20)) store.addSignal({ providerId: 'p.two', signalId: s.id });
    await advance(250);
    expect(store.signalCount).toBe(20);
    expect(store.refusal).toBeNull();
    store.addSignal({ providerId: 'p.two', signalId: 'n20' });
    await advance(250);
    expect(store.signalCount).toBe(20);
    expect(client.subscribeSignals).toHaveBeenCalledTimes(20);
    expect(store.refusal).toMatch(/At most 20 numeric streams.*p\.two\/n20/);
    // A report is not a numeric stream.
    store.addReport(REPORT);
    expect(store.selections).toHaveLength(21);
  });

  it('refuses what is not a numeric stream of the catalog', async () => {
    const { store } = await open();
    store.addSignal({ providerId: 'p.one', entityId: 'e1', signalId: 'mode' });
    store.addSignal({ providerId: 'p.one', signalId: 'depth' });
    store.addSignal({ providerId: 'p.two', signalId: 'nope' });
    expect(store.selections).toEqual([]);
  });

  it('never puts different units on one axis', async () => {
    const { store } = await open();
    store.addSignal(DEPTH);
    store.addSignal({ ...DEPTH, entityId: 'e2' });
    store.addSignal(SPEED);
    await advance(250);
    expect(store.data.charts.map((c) => [c.unit, c.series.length])).toEqual([
      ['m', 2],
      ['m/s', 1],
    ]);
  });

  it('publishes at most four times a second however fast data arrives', async () => {
    const { store, client } = await open();
    store.addSignal(DEPTH);
    await advance(250);
    let publications = 0;
    const stop = watch(
      () => store.data,
      () => publications++,
      { flush: 'sync' },
    );
    for (let i = 0; i < 100; i++) {
      handle(client).emit([now(DEPTH, i)]);
      await advance(10);
    }
    stop();
    expect(publications).toBeGreaterThan(0);
    expect(publications).toBeLessThanOrEqual(4);
  });

  it('expires observations after five minutes and discloses count truncation', async () => {
    const { store, client } = await open();
    store.addSignal(DEPTH);
    await advance(0);
    handle(client).emit(Array.from({ length: 20_005 }, (_, i) => now(DEPTH, i)));
    await advance(250);
    expect(store.data.total).toBe(20_000);
    expect(store.data.truncated).toBe(5);
    expect(store.data.signals.get(DEPTH_ID)?.truncated).toBe(5);
    await advance(300_000);
    expect(store.data.total).toBe(0);
    // The table still shows the newest observation.
    expect(store.data.signals.get(DEPTH_ID)?.latest?.value).toBe(20_004);
  });

  it('releases a subscription when its stream is removed and all when the workspace is left', async () => {
    const { store, client } = await open();
    const baseline = client.activeSubscriptionCount;
    store.addSignal(DEPTH);
    store.addSignal(SPEED);
    store.addReport(REPORT);
    await advance(250);
    expect(client.activeSubscriptionCount).toBe(baseline + 3);
    store.remove(DEPTH_ID);
    await advance(250);
    expect(client.activeSubscriptionCount).toBe(baseline + 2);
    await store.deactivate();
    expect(client.activeSubscriptionCount).toBe(baseline);
    expect(store.selections).toHaveLength(2);

    store.activate();
    await advance(250);
    expect(client.activeSubscriptionCount).toBe(baseline + 2);
    store.removeAll();
    await advance(250);
    expect(client.activeSubscriptionCount).toBe(baseline);
  });

  it('releases a subscription that is acknowledged after its stream was removed', async () => {
    const { store, client } = await open();
    const baseline = client.activeSubscriptionCount;
    store.addSignal(DEPTH);
    store.remove(DEPTH_ID);
    await advance(250);
    expect(client.activeSubscriptionCount).toBe(baseline);
  });

  it.each([
    { name: 'a snapshot recovery leaves a break', recovered: false, lines: [[1], [3]] },
    { name: 'a complete backfill closes the break', recovered: true, lines: [[1, 2, 3]] },
  ])('shows interrupted and recovering; $name', async ({ recovered, lines }) => {
    const { store, client } = await open();
    store.addSignal(DEPTH);
    await advance(0);
    handle(client).resolveSnapshot([]);
    handle(client).emit([now(DEPTH, 1)]);
    await advance(250);

    handle(client).state = 'interrupted';
    client.move('reconnecting');
    await advance(250);
    expect(store.data.signals.get(DEPTH_ID)?.status).toBe('interrupted');
    const missed = now(DEPTH, 2);
    await advance(250);

    handle(client).newSnapshot();
    handle(client).state = 'recovering';
    client.move('connected');
    await advance(250);
    expect(store.data.signals.get(DEPTH_ID)?.status).toBe('recovering');
    handle(client).resolveSnapshot([]);
    if (recovered) {
      handle(client).emit([missed], true);
      handle(client).recoveries = 1;
    }
    handle(client).state = 'live';
    handle(client).emit([now(DEPTH, 3)]);
    await advance(250);
    expect(store.data.signals.get(DEPTH_ID)?.status).toBe('live');
    expect(chartLines(store)).toEqual(lines);
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
  });

  it('resubscribes once after a delivery gap, keeps the break and then reports a repeated gap', async () => {
    const { store, client } = await open();
    store.addSignal(DEPTH);
    await advance(0);
    handle(client).emit([now(DEPTH, 1)]);
    const gap = () =>
      new MoavDeliveryGapError({
        gatewaySessionId: 'session-1',
        generation: '1',
        subscriptionId: 'x',
        subscriptionRevision: 1,
        afterBatchSequence: '1',
        lost: '7',
        reason: 'queueOverflow',
        closed: true,
      });
    handle(client).end({ state: 'faulted', error: gap() });
    await advance(250);
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(store.data.signals.get(DEPTH_ID)?.notice).toMatch(/Delivery gap \(7 observations lost\)/);
    handle(client).state = 'live';
    await advance(250);

    handle(client).end({ state: 'faulted', error: gap() });
    await advance(250);
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(store.data.signals.get(DEPTH_ID)).toMatchObject({ status: 'failed' });
    expect(store.data.signals.get(DEPTH_ID)?.error).toMatch(/again/);

    store.retry(DEPTH_ID);
    await advance(0);
    handle(client).emit([now(DEPTH, 2)]);
    await advance(250);
    expect(chartLines(store)).toEqual([[1], [2]]);
  });

  it('subscribes with a snapshot recovery when the gateway has no history', async () => {
    const { store, client } = await open();
    client.subscribeErrors.push(new MoavApiError(503, { code: 'HISTORY_UNAVAILABLE' }));
    store.addSignal(DEPTH);
    await advance(250);
    expect(handle(client).options.recovery).toBe('snapshot');
    expect(store.data.signals.get(DEPTH_ID)?.status).toBe('live');
  });

  it('subscribes a report and keeps its latest payload', async () => {
    const { store, client } = await open();
    store.addReport(REPORT);
    await advance(0);
    const report = (seq: string, level: number): ReportObservation => ({
      ...REPORT,
      catalogRevision: 'test-r1',
      schemaVersion: 1,
      gatewaySessionId: 'session-1',
      ingestionSequence: seq,
      observationRef: `r-${seq}`,
      receivedTimestamp: new Date().toISOString(),
      validity: 'valid',
      flags: [],
      data: { level },
    });
    handle(client).resolveSnapshot([state(REPORT, report('1', 1))]);
    await advance(250);
    handle(client).emit([report('2', 2)]);
    await advance(250);
    expect(store.data.reports.get(reportSelectionId(REPORT))?.latest?.data).toEqual({ level: 2 });
  });

  it('hands the numeric streams and the visible interval to history', async () => {
    const { store, client } = await open();
    expect(store.investigate()).toBe(false);
    store.addSignal(DEPTH);
    store.addReport(REPORT);
    await advance(0);
    handle(client, 0).emit([now(DEPTH, 1)]);
    await advance(2000);
    expect(store.investigate()).toBe(true);
    const investigation = useInvestigationStore();
    expect(investigation.targetWorkspaceId).toBe('history');
    expect(investigation.streams).toEqual([DEPTH]);
    expect(investigation.interval?.timeBasis).toBe('received');
    expect(investigation.interval?.from).toBe(new Date(START + 250).toISOString());
    expect(Date.parse(investigation.interval?.to ?? '')).toBeGreaterThan(START + 1000);
  });

  it('remembers the selection per deployment, adapter and source', async () => {
    const first = await open();
    first.store.addSignal(DEPTH);
    first.store.addSignal(SPEED);
    first.store.addReport(REPORT);
    const key = `moav-demo:live:${JSON.stringify(['http://gateway.test', 'adapter-1'])}`;
    expect(Object.keys((JSON.parse(stored.get(key) ?? '{}') as { sources: object }).sources)).toEqual([
      'p.one',
      'p.two',
    ]);
    await first.store.deactivate();
    await first.session.stop();

    setActivePinia(createPinia());
    const { store } = await open();
    expect(store.selections.map((s) => s.key)).toEqual([DEPTH, SPEED, REPORT]);
    expect(store.notice).toBeNull();
  });

  it('drops stored entries that are gone or changed type, with a notice', async () => {
    const first = await open();
    first.store.addSignal(DEPTH);
    first.store.addSignal(SPEED);
    first.store.addReport(REPORT);
    await first.store.deactivate();
    await first.session.stop();

    setActivePinia(createPinia());
    const { store } = await open({
      catalog: {
        ...CATALOG,
        signals: CATALOG.signals.map((s) => (s.id === 'depth' ? { ...s, unit: 'ft' } : s)),
        reports: CATALOG.reports.filter((r) => r.id !== 'p.two.report'),
      },
    });
    expect(store.selections.map((s) => s.key)).toEqual([SPEED]);
    expect(store.notice).toContain('p.one/e1/depth');
    expect(store.notice).toContain('p.two/p.two.report');
  });

  it('keeps the selections of another adapter apart', async () => {
    const { session, store, client } = await open();
    store.addSignal(DEPTH);
    await advance(250);
    client.catalog = { ...CATALOG, adapterInstanceId: 'adapter-2' };
    await session.retryCatalog();
    await advance(250);
    expect(store.selections).toEqual([]);
    expect(client.activeSubscriptionCount).toBe(1);
    client.catalog = CATALOG;
    await session.retryCatalog();
    await advance(250);
    expect(store.selections.map((s) => s.key)).toEqual([DEPTH]);
  });

  it('releases a stream whose type changes while selected', async () => {
    const { session, store, client } = await open();
    store.addSignal(DEPTH);
    store.addSignal(SPEED);
    await advance(250);
    client.catalog = {
      ...CATALOG,
      signals: CATALOG.signals.map((s) => (s.id === 'depth' ? { ...s, valueType: 'string' as const } : s)),
    };
    await session.retryCatalog();
    await advance(250);
    expect(store.selections.map((s) => s.key)).toEqual([SPEED]);
    expect(client.activeSubscriptionCount).toBe(2);
    expect(store.notice).toContain('depth');
  });

  it('releases on page hide and subscribes the selection again on restore', async () => {
    const { session, store, client } = await open();
    store.addSignal(DEPTH);
    await advance(250);
    await session.stop();
    expect(handle(client).ended).toBe(true);
    expect(store.data.total).toBe(0);

    await session.resume();
    await advance(250);
    const second = FakeClient.instances.at(-1) as FakeClient;
    expect(second).not.toBe(client);
    expect(handle(second).options.streams).toEqual([DEPTH]);
  });

  it('subscribes only after the catalog was revalidated on the new connection', async () => {
    const { store, client } = await open();
    client.move('reconnecting');
    await advance(0);
    store.addSignal(DEPTH);
    expect(store.selections).toHaveLength(1);
    let answer!: (catalog: CatalogManifest) => void;
    client.getCatalog.mockImplementationOnce(() => new Promise((resolve) => (answer = resolve)));
    client.move('connected');
    await advance(250);
    expect(client.subscribeSignals).not.toHaveBeenCalled();
    expect(store.data.signals.get(DEPTH_ID)?.status).toBe('waitingForCatalog');
    answer(CATALOG);
    await advance(250);
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
  });

  it('records the recovery of its own subscriptions in the connection timeline', async () => {
    const { store, client } = await open();
    const timeline = useTimelineStore();
    store.addSignal(DEPTH);
    await advance(250);
    const live = handle(client);
    client.move('reconnecting');
    live.state = 'interrupted';
    await advance(250);
    client.move('connected');
    live.emit([now(DEPTH, 1)], true);
    live.state = 'live';
    live.recoveries = 1;
    await advance(250);
    const entries = [...timeline.entries].reverse();
    expect(entries.map((e) => e.kind)).toEqual(['disconnect', 'reconnect', 'revalidation', 'backfill']);
    expect(entries[3]?.text).toContain('Depth');
    expect(entries[3]?.text).toContain('1 recovered');
  });

  it('records a gap in the timeline when a batch or a subscription of its own is lost', async () => {
    const { store, client } = await open();
    const timeline = useTimelineStore();
    store.addSignal(DEPTH);
    await advance(250);
    handle(client).discontinuities = 1;
    await advance(250);
    handle(client).end({ state: 'faulted', error: new Error('delivery lost') });
    await advance(250);
    expect(timeline.entries.filter((e) => e.kind === 'gap')).toHaveLength(2);
  });

  it('counts the duplicate and late observations it does not draw, for as long as the window', async () => {
    const { store, client } = await open();
    store.addSignal(DEPTH);
    await advance(0);
    handle(client).emit([
      now(DEPTH, 1),
      now(DEPTH, 2, { flags: ['duplicate'] }),
      now(DEPTH, 3, { flags: ['outOfOrder'] }),
    ]);
    await advance(250);
    expect(chartLines(store)).toEqual([[1]]);
    expect(store.data.charts[0]?.series[0]?.skipped).toBe(2);
    await advance(301_000);
    expect(store.data.charts[0]?.series[0]?.skipped).toBe(0);
  });

  it('lets the removal notice be dismissed, and drops it on the next selection change', async () => {
    const { store } = await open();
    store.notice = 'Removed from the selection.';
    store.dismissNotice();
    expect(store.notice).toBeNull();
    store.notice = 'Removed from the selection.';
    store.addSignal(DEPTH);
    expect(store.notice).toBeNull();
    store.notice = 'Removed from the selection.';
    store.remove(DEPTH_ID);
    expect(store.notice).toBeNull();
  });

  it('says when a delivery gap happened and stops saying it once it left the window', async () => {
    const { store, client } = await open();
    store.addSignal(DEPTH);
    await advance(0);
    handle(client).end({
      state: 'faulted',
      error: new MoavDeliveryGapError({
        gatewaySessionId: 'session-1',
        generation: '1',
        subscriptionId: 'x',
        subscriptionRevision: 1,
        afterBatchSequence: '1',
        lost: '7',
        reason: 'queueOverflow',
        closed: true,
      }),
    });
    await advance(250);
    expect(store.data.signals.get(DEPTH_ID)?.notice).toContain('at 12:00:00');
    await advance(301_000);
    expect(store.data.signals.get(DEPTH_ID)?.notice).toBeNull();
  });
});
