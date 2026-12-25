import { MoavApiError, MoavConnectionError, MoavDeliveryGapError, observationValue } from '@moav/client';
import type {
  CatalogManifest,
  CommunicationClient,
  CurrentReportState,
  CurrentSignalState,
  Freshness,
  ReportKey,
  ReportObservation,
  ReportSubscription,
  SignalObservation,
  SignalSubscription,
  StreamKey,
  SubscribeSignalsOptions,
} from '@moav/client';
import { defineStore } from 'pinia';
import { computed, ref, shallowRef, watch } from 'vue';
import { compareSequence, findSignal, sourceOptions } from '../../catalog';
import { describeError, exactText, formatClock } from '../../format';
import { useInvestigationStore } from '../../stores/investigation';
import { PROVIDER_START_RETRY_MS, isProviderStarting, useSessionStore } from '../../stores/session';
import { progressOf, useTimelineStore } from '../../stores/timeline';
import type { Progress } from '../../stores/timeline';
import { segments, silenceLimit, valueRange } from './chart';
import type { Vertex } from './chart';
import {
  MAX_REPORT_STREAMS,
  MAX_SIGNAL_STREAMS,
  loadSelections,
  revalidate,
  saveSelections,
  selectReportKey,
  selectSignalKey,
  selectionLabel,
} from './selection';
import type { PreferenceStorage, Scope, Selected } from './selection';
import { LiveWindow, WINDOW_LIMITS } from './window';

/** Rendering is published at most four times a second. */
export const PUBLISH_INTERVAL_MS = 250;
/** Without news, what depends on time (window expiry, freshness) is refreshed this often. */
const IDLE_PUBLISH_MS = 1000;
/** How many times in a row a delivery gap triggers a new subscription before the stream is reported as failed. */
export const GAP_RESUBSCRIBE_LIMIT = 1;
const CHART_COLUMNS = 600;
export const HISTORY_WORKSPACE_ID = 'history';

export type StreamStatus =
  | 'waitingForConnection'
  | 'waitingForCatalog'
  | 'subscribing'
  | 'initializing'
  | 'live'
  | 'recovering'
  | 'interrupted'
  | 'closed'
  | 'failed';

/** How the shown observation reached the application. */
export type Origin = 'snapshot' | 'live' | 'recovered';

interface Row {
  readonly status: StreamStatus;
  readonly error: string | null;
  readonly notice: string | null;
  /** Delivery mode the gateway made effective. */
  readonly delivery: string | undefined;
  readonly origin: Origin | undefined;
  /** How often a newer observation replaced the shown one. */
  readonly updates: number;
}

export interface SignalRow extends Row {
  readonly latest: SignalObservation | undefined;
  readonly freshness: Freshness;
  readonly truncated: number;
}

export interface ReportRow extends Row {
  readonly latest: ReportObservation | undefined;
}

export interface ChartSeries {
  readonly id: string;
  readonly name: string;
  /** Source and entity. */
  readonly origin: string;
  /** Stable for as long as the stream is selected. */
  readonly slot: number;
  readonly lines: readonly (readonly Vertex[])[];
  /** Duplicate and late occurrences of the window, which are not drawn. */
  readonly skipped: number;
}

export interface Chart {
  readonly key: string;
  readonly unit: string | undefined;
  readonly title: string;
  readonly min: number;
  readonly max: number;
  readonly series: readonly ChartSeries[];
}

export interface LiveData {
  /** The visible interval, in gateway receipt time. */
  readonly from: number;
  readonly to: number;
  readonly signals: ReadonlyMap<string, SignalRow>;
  readonly reports: ReadonlyMap<string, ReportRow>;
  readonly charts: readonly Chart[];
  readonly total: number;
  readonly truncated: number;
}

const EMPTY_DATA: LiveData = {
  from: 0,
  to: 0,
  signals: new Map(),
  reports: new Map(),
  charts: [],
  total: 0,
  truncated: 0,
};

interface Subscription {
  readonly abort: AbortController;
  readonly backfill: boolean;
  handle?: SignalSubscription | ReportSubscription;
  /** The handle's snapshot promise already listened to; the SDK makes a new one after a reconnect. */
  snapshot?: Promise<unknown>;
  discontinuities: number;
  /** What the connection timeline has recorded of the handle. */
  seen: Progress;
}

/** Everything known about one selected stream while the workspace is open. */
interface Runtime {
  sub?: Subscription | undefined;
  error: string | null;
  notice: string | null;
  /** When `notice` was raised; it is dropped once that has left the window. */
  noticeAt: number;
  /** True once a subscription existed, so that a later one is a revalidation. */
  subscribed: boolean;
  gapRetries: number;
  signal?: SignalObservation | undefined;
  report?: ReportObservation | undefined;
  origin?: Origin | undefined;
  updates: number;
  freshAt?: number | undefined;
  snapshotFreshness?: Freshness | undefined;
  /** Delivery was interrupted and it is not yet known whether observations are missing. */
  interrupted: boolean;
  interruptedAfter?: number | undefined;
  publishedStatus?: StreamStatus;
}

function freshRuntime(): Runtime {
  return { error: null, notice: null, noticeAt: 0, subscribed: false, gapRetries: 0, updates: 0, interrupted: false };
}

function browserStorage(): PreferenceStorage | undefined {
  try {
    return globalThis.localStorage;
  } catch {
    return undefined;
  }
}

/** `ack` throws while the SDK subscribes the handle again after a reconnect. */
function effectiveDelivery(handle: SignalSubscription | ReportSubscription | undefined): string | undefined {
  try {
    return handle?.ack.effective?.delivery;
  } catch {
    return undefined;
  }
}

/** A newer observation of the same gateway session, or one of another session. */
function supersedes(next: SignalObservation | ReportObservation, shown: typeof next | undefined): boolean {
  return (
    !shown ||
    shown.gatewaySessionId !== next.gatewaySessionId ||
    compareSequence(next.ingestionSequence, shown.ingestionSequence) > 0
  );
}

function plotValue(observation: SignalObservation): number | null {
  const value = observationValue(observation);
  if (value.kind !== 'present' || observation.validity === 'invalid') {
    return null;
  }
  const number = Number(exactText(value.value));
  return Number.isFinite(number) ? number : null;
}

/** The selected streams, their subscriptions and the application-owned live window. */
export const useMoavStore = defineStore('live', () => {
  const session = useSessionStore();
  const investigation = useInvestigationStore();
  const recorder = useTimelineStore();
  const storage = browserStorage();
  // Not reactive: handles and observations are owned here; templates see the published `data` only.
  const runtimes = new Map<string, Runtime>();
  const slots = new Map<string, number>();
  const liveWindow = new LiveWindow();
  let scope: Scope | undefined;
  let active = false;
  let timer: ReturnType<typeof setInterval> | undefined;
  let dirty = false;
  let publishedAt = 0;
  /** Gateway clock minus the local clock, estimated from live deliveries. */
  let clockOffset: number | undefined;
  /** The gateway refused a backfill policy; reconnects then recover from a snapshot. */
  let historyUnavailable = false;

  const selections = shallowRef<readonly Selected[]>([]);
  const data = shallowRef<LiveData>(EMPTY_DATA);
  /** Why the last selection was refused. */
  const refusal = ref<string | null>(null);
  /** Selections that were dropped because the catalog no longer declares them. */
  const notice = ref<string | null>(null);

  const catalog = computed(() => session.catalog);
  const signalCount = computed(() => selections.value.filter((s) => s.kind === 'signal').length);
  const selectedIds = computed(() => new Set(selections.value.map((s) => s.id)));

  // ---- Selection ----------------------------------------------------------------------------------------------------

  function persist(): void {
    if (scope) {
      saveSelections(storage, scope, selections.value);
    }
  }

  function assignSlot(id: string): void {
    const used = new Set(slots.values());
    let slot = 0;
    while (used.has(slot)) slot++;
    slots.set(id, slot);
  }

  function dismissNotice(): void {
    notice.value = null;
  }

  function add(selected: Selected | undefined): void {
    refusal.value = null;
    notice.value = null;
    if (!selected || selectedIds.value.has(selected.id)) {
      return;
    }
    const limit = selected.kind === 'signal' ? MAX_SIGNAL_STREAMS : MAX_REPORT_STREAMS;
    if (selections.value.filter((s) => s.kind === selected.kind).length >= limit) {
      const what = selected.kind === 'signal' ? 'numeric streams' : 'reports';
      refusal.value = `At most ${limit} ${what} can be selected. Remove one before adding ${selectionLabel(selected)}.`;
      return;
    }
    selections.value = [...selections.value, selected];
    assignSlot(selected.id);
    persist();
    sync();
  }

  function addSignal(key: StreamKey): void {
    add(catalog.value ? selectSignalKey(catalog.value, key) : undefined);
  }

  function addReport(key: ReportKey): void {
    add(catalog.value ? selectReportKey(catalog.value, key) : undefined);
  }

  /** Releases and forgets one selection, without persisting. */
  function drop(id: string): void {
    const runtime = runtimes.get(id);
    if (runtime) {
      void release(runtime);
      runtimes.delete(id);
    }
    liveWindow.remove(id);
    slots.delete(id);
    selections.value = selections.value.filter((s) => s.id !== id);
    dirty = true;
  }

  function remove(id: string): void {
    refusal.value = null;
    notice.value = null;
    drop(id);
    persist();
  }

  function removeAll(): void {
    refusal.value = null;
    notice.value = null;
    for (const { id } of selections.value) drop(id);
    persist();
  }

  /**
   * Keeps only what the catalog still declares with the same type, and loads the stored selections when the adapter
   * (or deployment) is another one than before.
   */
  function applyCatalog(manifest: CatalogManifest): void {
    historyUnavailable = false;
    const next: Scope = { deployment: session.baseUrl ?? '', adapter: manifest.adapterInstanceId };
    const rescoped = scope?.deployment !== next.deployment || scope.adapter !== next.adapter;
    let candidates = selections.value;
    if (rescoped) {
      if (candidates.length) {
        for (const { id } of candidates) drop(id);
      }
      scope = next;
      candidates = loadSelections(storage, next);
    }
    const kept: Selected[] = [];
    const lost: string[] = [];
    const count = { signal: 0, report: 0 };
    for (const candidate of candidates) {
      const current = revalidate(manifest, candidate);
      const limit = candidate.kind === 'signal' ? MAX_SIGNAL_STREAMS : MAX_REPORT_STREAMS;
      if (current && count[current.kind] < limit) {
        count[current.kind]++;
        kept.push(current);
      } else {
        lost.push(selectionLabel(candidate));
        if (!rescoped) drop(candidate.id);
      }
    }
    if (rescoped) {
      for (const { id } of kept) assignSlot(id);
      selections.value = kept;
    }
    if (lost.length) {
      notice.value = `Removed from the selection, no longer in the catalog or changed type: ${lost.join(', ')}.`;
    }
    persist();
    dirty = true;
  }

  // ---- Subscriptions ------------------------------------------------------------------------------------------------

  /** Subscribes every selection that has no subscription and no error, once connection and catalog allow it. */
  function sync(): void {
    const client = session.client();
    if (!active || !client || client.connectionState !== 'connected' || !session.catalogCurrent) {
      dirty = true;
      return;
    }
    for (const selected of selections.value) {
      let runtime = runtimes.get(selected.id);
      if (!runtime) {
        runtime = freshRuntime();
        runtimes.set(selected.id, runtime);
      }
      if (!runtime.sub && !runtime.error) {
        void subscribe(client, selected, runtime);
      }
    }
    dirty = true;
  }

  async function subscribe(client: CommunicationClient, selected: Selected, runtime: Runtime): Promise<void> {
    const sub: Subscription = {
      abort: new AbortController(),
      backfill: !historyUnavailable,
      discontinuities: 0,
      seen: progressOf(),
    };
    runtime.sub = sub;
    const recovery: SubscribeSignalsOptions['recovery'] = sub.backfill
      ? { mode: 'historicalBackfill', durationMs: WINDOW_LIMITS.durationMs }
      : 'snapshot';
    const options = {
      delivery: 'everyObservation' as const,
      includeSnapshot: true,
      recovery,
      signal: sub.abort.signal,
    };
    let handle: SignalSubscription | ReportSubscription;
    try {
      handle =
        selected.kind === 'signal'
          ? await client.subscribeSignals({ ...options, streams: [selected.key] })
          : await client.subscribeReports({ ...options, streams: [selected.key] });
    } catch (error) {
      if (runtime.sub !== sub) {
        return;
      }
      runtime.sub = undefined;
      if (sub.backfill && error instanceof MoavApiError && !isProviderStarting(error)) {
        // No history to backfill from: recover from a snapshot instead.
        historyUnavailable = true;
        await subscribe(client, selected, runtime);
        return;
      }
      failed(selected, runtime, error);
      return;
    }
    if (runtime.sub !== sub) {
      await handle.unsubscribe().catch(() => undefined);
      return;
    }
    sub.handle = handle;
    sub.seen = progressOf(handle);
    if (runtime.subscribed) {
      const text = `${describe(selected).name}: Handle revalidated with a new subscription`;
      recorder.record('revalidation', selected.key.providerId, text);
    }
    runtime.subscribed = true;
    attach(selected, runtime, sub, handle);
  }

  function attach(
    selected: Selected,
    runtime: Runtime,
    sub: Subscription,
    handle: SignalSubscription | ReportSubscription,
  ): void {
    if (selected.kind === 'signal') {
      (handle as SignalSubscription).onBatch((batch) => {
        if (runtime.sub !== sub) return;
        if (batch.recovered) sub.seen.recovered += batch.observations.length;
        for (const observation of batch.observations) {
          if (!batch.recovered) {
            const offset = Date.parse(observation.receivedTimestamp) - Date.now();
            clockOffset = Math.max(clockOffset ?? offset, offset);
          }
          acceptSignal(selected.id, runtime, observation, batch.recovered ? 'recovered' : 'live');
        }
        runtime.gapRetries = 0;
      });
    } else {
      (handle as ReportSubscription).onBatch((batch) => {
        if (runtime.sub !== sub) return;
        if (batch.recovered) sub.seen.recovered += batch.observations.length;
        for (const observation of batch.observations) {
          acceptReport(runtime, observation, batch.recovered ? 'recovered' : 'live');
        }
        runtime.gapRetries = 0;
      });
    }
    void handle.closed.then((info) => {
      if (runtime.sub !== sub) return;
      runtime.sub = undefined;
      interrupt(selected.id, runtime);
      if (info.error) {
        const why = `${describe(selected).name}: Gap: observations may be missing, ${describeError(info.error)}`;
        recorder.record('gap', selected.key.providerId, why);
        failed(selected, runtime, info.error);
      }
      dirty = true;
    });
    listenForSnapshot(selected, runtime, sub);
    dirty = true;
  }

  function listenForSnapshot(selected: Selected, runtime: Runtime, sub: Subscription): void {
    const handle = sub.handle;
    if (!handle || sub.snapshot === handle.snapshot) {
      return;
    }
    sub.snapshot = handle.snapshot;
    void (handle.snapshot as Promise<readonly (CurrentSignalState | CurrentReportState)[]>).then(
      (states) => {
        if (runtime.sub !== sub) return;
        // One stream per subscription.
        const state = states[0];
        const latest = state?.latest;
        const shown = runtime.signal ?? runtime.report;
        if (!latest) {
          // Nothing from an earlier gateway session is current in this one.
          if (shown && shown.gatewaySessionId !== handle.ack.gatewaySessionId) {
            runtime.signal = runtime.report = runtime.origin = undefined;
          }
        } else if (selected.kind === 'signal') {
          runtime.snapshotFreshness = (state as CurrentSignalState).freshness;
          acceptSignal(selected.id, runtime, latest as SignalObservation, 'snapshot');
        } else {
          acceptReport(runtime, latest as ReportObservation, 'snapshot');
        }
        dirty = true;
      },
      () => undefined,
    );
  }

  function acceptSignal(id: string, runtime: Runtime, observation: SignalObservation, origin: Origin): void {
    const at = Date.parse(observation.receivedTimestamp);
    // Duplicate and late occurrences never replace current state and are not drawn; they are counted.
    if (observation.flags.includes('duplicate') || observation.flags.includes('outOfOrder')) {
      liveWindow.skip(id, observation.observationRef, at);
      dirty = true;
      return;
    }
    liveWindow.add(id, { at, ref: observation.observationRef, y: plotValue(observation) });
    if (supersedes(observation, runtime.signal)) {
      runtime.signal = observation;
      runtime.origin = origin;
      runtime.updates++;
      if (observation.availability !== 'absent') {
        runtime.freshAt = at;
      }
    }
    dirty = true;
  }

  function acceptReport(runtime: Runtime, observation: ReportObservation, origin: Origin): void {
    if (observation.flags.includes('duplicate') || observation.flags.includes('outOfOrder')) {
      return;
    }
    if (supersedes(observation, runtime.report)) {
      runtime.report = observation;
      runtime.origin = origin;
      runtime.updates++;
      dirty = true;
    }
  }

  function failed(selected: Selected, runtime: Runtime, error: unknown): void {
    dirty = true;
    if (error instanceof MoavDeliveryGapError) {
      interrupt(selected.id, runtime);
      if (runtime.gapRetries < GAP_RESUBSCRIBE_LIMIT) {
        runtime.gapRetries++;
        runtime.noticeAt = Date.now();
        const time = formatClock(runtime.noticeAt);
        runtime.notice = `Delivery gap (${error.gap.lost} observations lost) at ${time}, resubscribed`;
        sync();
      } else {
        runtime.notice = null;
        runtime.error = `The subscription lost observations again after resubscribing: ${describeError(error)}`;
      }
      return;
    }
    if (error instanceof MoavConnectionError && session.client()?.connectionState !== 'connected') {
      // The session subscribes again once the connection is back.
      session.refreshConnectionState();
      return;
    }
    if (isProviderStarting(error)) {
      setTimeout(sync, PROVIDER_START_RETRY_MS);
      return;
    }
    runtime.error = describeError(error);
  }

  function retry(id: string): void {
    const runtime = runtimes.get(id);
    if (runtime) {
      runtime.error = null;
      runtime.gapRetries = 0;
      sync();
    }
  }

  async function release(runtime: Runtime): Promise<void> {
    const sub = runtime.sub;
    runtime.sub = undefined;
    if (!sub) {
      return;
    }
    sub.abort.abort();
    // A rejection means the handle is already gone (connection lost or client disposed).
    await sub.handle?.unsubscribe().catch(() => undefined);
  }

  // ---- Gaps and publishing ------------------------------------------------------------------------------------------

  function interrupt(id: string, runtime: Runtime): void {
    if (!runtime.interrupted) {
      runtime.interrupted = true;
      runtime.interruptedAfter = liveWindow.lastTime(id);
    }
  }

  /** Once delivery is live again: keeps the break unless the SDK backfilled the whole outage. */
  function settleInterruption(id: string, runtime: Runtime): void {
    const handle = runtime.sub?.handle;
    if (!runtime.interrupted || handle?.state !== 'live' || session.connectionState !== 'connected') {
      return;
    }
    const backfilled = runtime.sub?.backfill === true && handle.recoveries > 0 && !handle.recoveryError;
    if (!backfilled && runtime.interruptedAfter !== undefined) {
      liveWindow.markGap(id, runtime.interruptedAfter);
    }
    runtime.interrupted = false;
    runtime.interruptedAfter = undefined;
    dirty = true;
  }

  function statusOf(runtime: Runtime): StreamStatus {
    if (runtime.error) {
      return 'failed';
    }
    const state = runtime.sub?.handle?.state;
    if (session.connectionState !== 'connected') {
      return state || runtime.signal || runtime.report ? 'interrupted' : 'waitingForConnection';
    }
    if (!runtime.sub) {
      return session.catalogCurrent ? 'subscribing' : 'waitingForCatalog';
    }
    if (state === 'interrupted') {
      return 'interrupted';
    }
    if (state === 'faulted') {
      return 'failed';
    }
    if (runtime.interrupted && state !== 'live') {
      return 'recovering';
    }
    return !state || state === 'pending' ? 'subscribing' : state;
  }

  function inspect(selected: Selected, sub: Subscription): void {
    if (sub.handle) {
      const { providerId } = selected.key;
      recorder.inspect(providerId, sub.handle, sub.seen, sub.backfill, describe(selected).name);
    }
  }

  const held = (): number => [...runtimes.values()].filter((runtime) => runtime.sub?.handle).length;
  recorder.holding(held);

  function serverNow(): number {
    return Date.now() + (clockOffset ?? 0);
  }

  function tick(): void {
    for (const selected of selections.value) {
      const runtime = runtimes.get(selected.id);
      if (!runtime?.sub?.handle) continue;
      const handle = runtime.sub.handle;
      listenForSnapshot(selected, runtime, runtime.sub);
      inspect(selected, runtime.sub);
      if (handle.discontinuities > runtime.sub.discontinuities) {
        runtime.sub.discontinuities = handle.discontinuities;
        const at = liveWindow.lastTime(selected.id);
        if (at !== undefined) liveWindow.markGap(selected.id, at);
        dirty = true;
      }
      settleInterruption(selected.id, runtime);
    }
    const changed = selections.value.some((s) => {
      const runtime = runtimes.get(s.id);
      return runtime !== undefined && statusOf(runtime) !== runtime.publishedStatus;
    });
    if (dirty || changed || Date.now() - publishedAt >= IDLE_PUBLISH_MS) {
      publish();
    }
  }

  function describe(selected: Selected): { source: string; entity: string; name: string; unit: string | undefined } {
    const manifest = catalog.value;
    const { providerId, entityId } = selected.key;
    const source = manifest && sourceOptions(manifest).find((s) => s.value === providerId)?.title;
    const entity = manifest?.entities.find((e) => e.providerId === providerId && e.id === entityId)?.displayName;
    const descriptor =
      selected.kind === 'signal'
        ? manifest && findSignal(manifest, providerId, selected.key.signalId)
        : manifest?.reports.find((r) => r.providerId === providerId && r.id === selected.key.reportId);
    return {
      source: source ?? providerId,
      entity: entity ?? entityId ?? '',
      name: descriptor?.displayName ?? (selected.kind === 'signal' ? selected.key.signalId : selected.key.reportId),
      unit: descriptor && 'unit' in descriptor ? descriptor.unit : undefined,
    };
  }

  function publish(): void {
    dirty = false;
    publishedAt = Date.now();
    const now = serverNow();
    liveWindow.prune(now);
    const signals = new Map<string, SignalRow>();
    const reports = new Map<string, ReportRow>();
    const charted: { selected: Selected & { kind: 'signal' }; runtime: Runtime | undefined }[] = [];
    let truncated = 0;
    let latestAt = now;
    for (const selected of selections.value) {
      const runtime = runtimes.get(selected.id) ?? freshRuntime();
      const status = statusOf(runtime);
      runtime.publishedStatus = status;
      if (runtime.notice && Date.now() - runtime.noticeAt > WINDOW_LIMITS.durationMs) runtime.notice = null;
      const row: Row = {
        status,
        error: runtime.error ?? null,
        notice: runtime.sub?.handle?.recoveryError
          ? `Recovery incomplete: ${runtime.sub.handle.recoveryError.message}`
          : runtime.notice,
        delivery: effectiveDelivery(runtime.sub?.handle),
        origin: runtime.origin,
        updates: runtime.updates,
      };
      if (selected.kind === 'report') {
        reports.set(selected.id, { ...row, latest: runtime.report });
        continue;
      }
      const manifest = catalog.value;
      const staleAfter = manifest && findSignal(manifest, selected.key.providerId, selected.key.signalId)?.staleAfterMs;
      let freshness: Freshness = 'neverReceived';
      if (runtime.signal) {
        freshness =
          staleAfter === undefined || staleAfter === null || runtime.freshAt === undefined
            ? (runtime.snapshotFreshness ?? 'unknown')
            : now - runtime.freshAt > staleAfter
              ? 'stale'
              : 'fresh';
      }
      const dropped = liveWindow.truncated(selected.id);
      truncated += dropped;
      latestAt = Math.max(latestAt, liveWindow.lastTime(selected.id) ?? now);
      signals.set(selected.id, { ...row, latest: runtime.signal, freshness, truncated: dropped });
      charted.push({ selected, runtime });
    }
    const to = latestAt;
    const from = liveWindow.earliest() ?? to;
    data.value = { from, to, signals, reports, charts: charts(charted, from, to), total: liveWindow.total, truncated };
  }

  /** One chart per unit; streams without a unit share a chart only with the same signal. */
  function charts(
    streams: readonly { selected: Selected & { kind: 'signal' }; runtime: Runtime | undefined }[],
    from: number,
    to: number,
  ): Chart[] {
    const groups = new Map<string, { unit: string | undefined; title: string; series: ChartSeries[] }>();
    for (const { selected, runtime } of streams) {
      const { source, entity, name, unit } = describe(selected);
      const key = JSON.stringify(unit ? [unit] : [null, selected.key.providerId, selected.key.signalId]);
      let group = groups.get(key);
      if (!group) {
        group = { unit, title: unit ?? `${name} (no unit)`, series: [] };
        groups.set(key, group);
      }
      const manifest = catalog.value;
      const descriptor = manifest && findSignal(manifest, selected.key.providerId, selected.key.signalId);
      const pending = runtime?.interruptedAfter;
      const lines = segments(liveWindow.points(selected.id), {
        gaps: pending === undefined ? liveWindow.gaps(selected.id) : [...liveWindow.gaps(selected.id), pending],
        maxSilenceMs: descriptor ? silenceLimit(descriptor) : undefined,
        from,
        to,
        columns: CHART_COLUMNS,
      });
      group.series.push({
        id: selected.id,
        name,
        origin: [source, entity].filter(Boolean).join(', '),
        slot: slots.get(selected.id) ?? 0,
        lines,
        skipped: liveWindow.skippedCount(selected.id),
      });
    }
    return [...groups].map(([key, group]) => ({ key, ...group, ...valueRange(group.series.map((s) => s.lines)) }));
  }

  // ---- Lifecycle ----------------------------------------------------------------------------------------------------

  function releaseAll(): Promise<void> {
    const releases = [...runtimes.values()].map(release);
    runtimes.clear();
    liveWindow.clear();
    data.value = EMPTY_DATA;
    return Promise.all(releases).then(() => undefined);
  }

  /** The workspace is on screen: subscribe the selection and start rendering. */
  function activate(): void {
    if (active) return;
    active = true;
    if (session.catalog && !scope) {
      applyCatalog(session.catalog);
    }
    timer = setInterval(tick, PUBLISH_INTERVAL_MS);
    sync();
  }

  /** The workspace was left: release every subscription. The selection is kept. */
  async function deactivate(): Promise<void> {
    active = false;
    clearInterval(timer);
    timer = undefined;
    refusal.value = null;
    for (const selected of selections.value) {
      const sub = runtimes.get(selected.id)?.sub;
      if (sub) inspect(selected, sub);
    }
    if (session.started && session.connectionState !== 'connected' && held()) recorder.abandoned('Live');
    await releaseAll();
  }

  /** Hands the selected numeric streams and the visible interval to the history workspace. */
  function investigate(): boolean {
    const streams = selections.value.flatMap((s) => (s.kind === 'signal' ? [s.key] : []));
    const { from, to } = data.value;
    if (!streams.length || !to) {
      return false;
    }
    investigation.open(HISTORY_WORKSPACE_ID, {
      streams,
      // Half-open [from, to): the newest point is included.
      interval: { from: new Date(from).toISOString(), to: new Date(to + 1).toISOString(), timeBasis: 'received' },
    });
    return true;
  }

  watch(
    () => session.connectionState,
    (state, previous) => {
      if (previous === 'connected' && state !== 'connected') {
        for (const [id, runtime] of runtimes) interrupt(id, runtime);
      }
      dirty = true;
    },
    { flush: 'sync' },
  );

  session.extend({
    onCatalog: applyCatalog,
    onReady: sync,
    onStopping: async () => {
      await releaseAll();
      return undefined;
    },
  });

  return {
    selections,
    selectedIds,
    signalCount,
    data,
    refusal,
    notice,
    dismissNotice,
    describe,
    addSignal,
    addReport,
    remove,
    removeAll,
    retry,
    investigate,
    activate,
    deactivate,
  };
});
