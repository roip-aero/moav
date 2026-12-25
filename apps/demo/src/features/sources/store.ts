import { MoavApiError } from '@moav/client';
import type {
  CatalogManifest,
  CommunicationClient,
  GatewayCounters,
  OriginCounters,
  OriginHealth,
  SignalObservation,
  SignalSubscription,
  StreamKey,
} from '@moav/client';
import { defineStore } from 'pinia';
import { computed, ref, shallowRef, watch } from 'vue';
import { isNumericSignal, resolveStream } from '../../catalog';
import { describeError, formatTimestamp } from '../../format';
import { useSessionStore } from '../../stores/session';
import { buildInput, degradedMessage, latestHealth, parseFields, simulationControls, sourceState } from './model';
import type { DeclaredControl, Field, FieldValues, SourceState } from './model';

const TICK_MS = 250;
const POLL_MS = 2000;
export const TIMELINE_LIMIT = 100;
const REQUEST_LIMIT = 5;
const BACKFILL_MS = 5 * 60 * 1000;
/** How many times in a row a lost subscription is replaced before the source is left unwatched. */
const RESUBSCRIBE_LIMIT = 3;

export type TimelineKind = 'disconnect' | 'reconnect' | 'revalidation' | 'backfill' | 'gap' | 'source' | 'request';

export interface TimelineEntry {
  readonly id: number;
  readonly at: string;
  readonly kind: TimelineKind;
  /** Display name of the source, or `null` for the client connection. */
  readonly source: string | null;
  readonly text: string;
}

export interface RequestEntry {
  readonly id: number;
  readonly providerId: string;
  readonly operationId: string;
  readonly kind: string;
  readonly requestId: string | null;
  readonly status: string;
  readonly error: string | null;
  readonly result: unknown;
  /** True while the request is accepted but its outcome has not been read. */
  readonly open: boolean;
}

export interface Control extends DeclaredControl {
  /** `undefined` while the input schema loads, `null` when it cannot be edited generically. */
  readonly fields: readonly Field[] | null | undefined;
  readonly schemaError: string | null;
  readonly pending: boolean;
}

export interface SourceCard {
  readonly providerId: string;
  readonly name: string;
  readonly state: SourceState;
  readonly health: OriginHealth | undefined;
  /** Gateway receipt time of the newest observation of the watched stream. */
  readonly lastDataAt: string | null;
  readonly watched: string | null;
  readonly watchError: string | null;
  readonly controls: readonly Control[];
  readonly counts: OriginCounters | undefined;
  readonly requests: readonly RequestEntry[];
}

/** One subscription per source; it shows what the connection does to a live handle. */
interface Probe {
  readonly providerId: string;
  handle?: SignalSubscription | undefined;
  abort?: AbortController | undefined;
  backfill: boolean;
  subscribed: boolean;
  failures: number;
  recoveries: number;
  discontinuities: number;
  recovered: number;
}

interface Schema {
  readonly fields?: readonly Field[] | null;
  readonly error?: string;
}

const schemaKey = (control: DeclaredControl): string =>
  `${control.operation.inputSchema.schemaId}@${control.operation.inputSchema.version}`;

/** `crypto.randomUUID` needs a secure context; `getRandomValues` does not. */
function idempotencyKey(): string {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
}

/** The first numeric stream of a source, to watch its delivery. */
function probeStream(catalog: CatalogManifest, providerId: string): StreamKey | undefined {
  const entityId = catalog.entities.find((e) => e.providerId === providerId)?.id ?? null;
  for (const signal of catalog.signals) {
    if (signal.providerId === providerId && isNumericSignal(signal)) {
      const key = resolveStream(catalog, { providerId, entityId, signalId: signal.id });
      if (key) return key;
    }
  }
  return undefined;
}

export const useSourcesStore = defineStore('sources', () => {
  const session = useSessionStore();
  const probes = new Map<string, Probe>();
  let active = false;
  let timer: ReturnType<typeof setInterval> | undefined;
  let polledAt = 0;
  let sequence = 0;
  let wasDisconnected = false;

  /** The newest state seen of each source, pushed or polled; kept while the connection is away. */
  const known = shallowRef<ReadonlyMap<string, OriginHealth>>(new Map());
  const originCounts = shallowRef<readonly OriginCounters[]>([]);
  const gatewayCounts = shallowRef<GatewayCounters | null>(null);
  const pollError = ref<string | null>(null);
  const schemas = shallowRef<ReadonlyMap<string, Schema>>(new Map());
  const requests = shallowRef<readonly RequestEntry[]>([]);
  const timeline = shallowRef<readonly TimelineEntry[]>([]);
  const lastData = shallowRef<ReadonlyMap<string, string>>(new Map());
  const watchErrors = shallowRef<ReadonlyMap<string, string>>(new Map());
  const watched = shallowRef<ReadonlyMap<string, string>>(new Map());

  function sourceName(providerId: string): string {
    return session.catalog?.sources.find((s) => s.providerId === providerId)?.displayName || providerId;
  }

  function record(kind: TimelineKind, providerId: string | null, text: string): void {
    const entry = {
      id: ++sequence,
      at: new Date().toISOString(),
      kind,
      source: providerId === null ? null : sourceName(providerId),
      text,
    };
    timeline.value = [entry, ...timeline.value].slice(0, TIMELINE_LIMIT);
  }

  function withEntry<T>(map: ReadonlyMap<string, T>, key: string, value: T | undefined): ReadonlyMap<string, T> {
    const next = new Map(map);
    if (value === undefined) next.delete(key);
    else next.set(key, value);
    return next;
  }

  // ---- Cards --------------------------------------------------------------------------------------------------------

  /** A pushed state always applies; a polled one only when it is newer than what is known. */
  function learn(sources: readonly OriginHealth[], pushed: boolean): void {
    const next = new Map(known.value);
    for (const source of sources) {
      const newest = pushed ? source : latestHealth(next.get(source.providerId), source);
      if (newest) next.set(source.providerId, newest);
    }
    known.value = next;
  }

  watch(
    () => session.health,
    (health) => {
      if (health) learn(health.sources, true);
    },
    { immediate: true },
  );

  const healthBySource = computed(
    () => new Map((session.catalog?.sources ?? []).map((s) => [s.providerId, known.value.get(s.providerId)])),
  );

  const cards = computed<SourceCard[]>(() => {
    const manifest = session.catalog;
    if (!manifest) return [];
    return manifest.sources.map(({ providerId }) => {
      const health = healthBySource.value.get(providerId);
      const mine = requests.value.filter((r) => r.providerId === providerId);
      return {
        providerId,
        name: sourceName(providerId),
        state: sourceState(health),
        health,
        lastDataAt: lastData.value.get(providerId) ?? null,
        watched: watched.value.get(providerId) ?? null,
        watchError: watchErrors.value.get(providerId) ?? null,
        controls: simulationControls(manifest, providerId).map((declared) => {
          const schema = schemas.value.get(schemaKey(declared));
          return {
            ...declared,
            fields: schema?.fields,
            schemaError: schema?.error ?? null,
            pending: mine.some((r) => r.operationId === declared.operation.id && r.status === 'submitting'),
          };
        }),
        counts: originCounts.value.find((c) => c.providerId === providerId),
        requests: mine,
      };
    });
  });

  const banner = computed(() => degradedMessage(cards.value));
  /** True while what the cards show was read before the connection was lost. */
  const stale = computed(() => session.connectionState !== 'connected');

  // ---- Controls -----------------------------------------------------------------------------------------------------

  async function loadSchemas(): Promise<void> {
    const client = session.client();
    const manifest = session.catalog;
    if (!client || !manifest) return;
    const wanted = manifest.sources.flatMap((s) => simulationControls(manifest, s.providerId));
    await Promise.all(
      wanted.map(async (control) => {
        const key = schemaKey(control);
        if (schemas.value.get(key)?.fields !== undefined) return;
        const { schemaId, version } = control.operation.inputSchema;
        try {
          const descriptor = await client.getSchema(schemaId, version, { catalogRevision: manifest.revision });
          if (session.catalog?.revision === manifest.revision) {
            schemas.value = withEntry(schemas.value, key, { fields: parseFields(descriptor.schema) });
          }
        } catch (error) {
          schemas.value = withEntry(schemas.value, key, { error: describeError(error) });
        }
      }),
    );
  }

  function addRequest(entry: RequestEntry): void {
    const others = requests.value.filter((r) => r.providerId !== entry.providerId);
    const mine = requests.value.filter((r) => r.providerId === entry.providerId);
    requests.value = [...others, entry, ...mine.slice(0, REQUEST_LIMIT - 1)];
  }

  function updateRequest(id: number, change: Partial<RequestEntry>): void {
    requests.value = requests.value.map((r) => (r.id === id ? { ...r, ...change } : r));
  }

  function settle(id: number, detail: Awaited<ReturnType<CommunicationClient['getRequest']>>): void {
    const error = detail.outcome?.error;
    updateRequest(id, {
      status: detail.status,
      error: error ? `${error.code}: ${error.message}` : null,
      result: detail.outcome?.result,
      open: !detail.outcome,
    });
  }

  /** Submits one control to the one source that owns it, and follows the request to its outcome. */
  async function run(providerId: string, control: Control, values: FieldValues, entityId?: string): Promise<void> {
    const client = session.client();
    const operation = control.operation;
    if (!client || operation.providerId !== providerId || !control.fields) return;
    const entry: RequestEntry = {
      id: ++sequence,
      providerId,
      operationId: operation.id,
      kind: control.kind,
      requestId: null,
      status: 'submitting',
      error: null,
      result: undefined,
      open: false,
    };
    const built = buildInput(control.fields, values);
    if ('error' in built) {
      addRequest({ ...entry, status: 'invalid input', error: built.error });
      return;
    }
    addRequest(entry);
    let handle;
    try {
      handle = await client.submit({
        providerId,
        operationId: operation.id,
        operationVersion: operation.version,
        idempotencyKey: idempotencyKey(),
        input: built.input,
        ...(entityId ? { entityId } : {}),
      });
    } catch (error) {
      // The gateway's refusals are client errors or 503; anything else leaves the admission unknown.
      const refused = error instanceof MoavApiError && (error.status < 500 || error.status === 503);
      updateRequest(entry.id, {
        status: refused ? 'rejected' : 'not confirmed',
        error: describeError(error),
      });
      return;
    }
    updateRequest(entry.id, { requestId: handle.requestId, status: handle.accepted.status, open: true });
    try {
      settle(entry.id, await handle.wait());
      await poll();
    } catch (error) {
      updateRequest(entry.id, { error: `Outcome unknown: ${describeError(error)}` });
    } finally {
      handle.dispose();
    }
  }

  /** Reads an accepted request again; its ledger entry is authoritative. */
  async function revalidate(entry: RequestEntry): Promise<void> {
    const client = session.client();
    if (!client || !entry.requestId) return;
    try {
      const detail = await client.getRequest(entry.requestId);
      settle(entry.id, detail);
      record('request', entry.providerId, `Request ${entry.requestId} revalidated: ${detail.status}`);
    } catch (error) {
      updateRequest(entry.id, { error: `Outcome unknown: ${describeError(error)}` });
    }
  }

  // ---- Status and diagnostics ---------------------------------------------------------------------------------------

  async function poll(): Promise<void> {
    const client = session.client();
    if (!client || client.connectionState !== 'connected') return;
    polledAt = Date.now();
    try {
      const [status, diagnostics] = await Promise.all([client.getProviderStatus(), client.getSystemDiagnostics()]);
      if (session.client() !== client) return;
      learn(status.sources, false);
      originCounts.value = diagnostics.sources;
      gatewayCounts.value = diagnostics.gateway;
      pollError.value = null;
    } catch (error) {
      pollError.value = describeError(error);
    }
  }

  // ---- Watched streams ----------------------------------------------------------------------------------------------

  function sync(): void {
    const client = session.client();
    const manifest = session.catalog;
    if (!active || !client || !manifest || client.connectionState !== 'connected' || !session.catalogCurrent) return;
    for (const { providerId } of manifest.sources) {
      const key = probeStream(manifest, providerId);
      if (!key) continue;
      let probe = probes.get(providerId);
      if (!probe) {
        probe = {
          providerId,
          backfill: true,
          subscribed: false,
          failures: 0,
          recoveries: 0,
          discontinuities: 0,
          recovered: 0,
        };
        probes.set(providerId, probe);
      }
      if (!probe.handle && !probe.abort && probe.failures <= RESUBSCRIBE_LIMIT) {
        watched.value = withEntry(watched.value, providerId, key.signalId);
        void subscribe(client, probe, key);
      }
    }
  }

  function observed(providerId: string, observation: SignalObservation): void {
    const previous = lastData.value.get(providerId);
    if (!previous || Date.parse(observation.receivedTimestamp) > Date.parse(previous)) {
      lastData.value = withEntry(lastData.value, providerId, observation.receivedTimestamp);
    }
  }

  async function subscribe(client: CommunicationClient, probe: Probe, key: StreamKey): Promise<void> {
    const abort = new AbortController();
    probe.abort = abort;
    const current = (): boolean => probes.get(probe.providerId) === probe && probe.abort === abort;
    let handle: SignalSubscription;
    try {
      handle = await client.subscribeSignals({
        streams: [key],
        delivery: 'latest',
        includeSnapshot: true,
        recovery: probe.backfill ? { mode: 'historicalBackfill', durationMs: BACKFILL_MS } : 'snapshot',
        signal: abort.signal,
      });
    } catch (error) {
      if (!current()) return;
      probe.abort = undefined;
      if (probe.backfill && error instanceof MoavApiError) {
        // No history to backfill from: recovery then only restores current state.
        probe.backfill = false;
        await subscribe(client, probe, key);
        return;
      }
      probe.failures++;
      watchErrors.value = withEntry(watchErrors.value, probe.providerId, describeError(error));
      return;
    }
    if (!current()) {
      await handle.unsubscribe().catch(() => undefined);
      return;
    }
    probe.handle = handle;
    probe.recoveries = handle.recoveries;
    probe.discontinuities = handle.discontinuities;
    probe.recovered = 0;
    watchErrors.value = withEntry(watchErrors.value, probe.providerId, undefined);
    if (probe.subscribed) {
      record('revalidation', probe.providerId, 'Handle revalidated with a new subscription (current state only)');
    }
    probe.subscribed = true;
    handle.onBatch((batch) => {
      if (probe.handle !== handle) return;
      if (batch.recovered) probe.recovered += batch.observations.length;
      else probe.failures = 0;
      for (const observation of batch.observations) observed(probe.providerId, observation);
    });
    void handle.snapshot.then(
      (states) => {
        const latest = states[0]?.latest;
        if (probe.handle === handle && latest) observed(probe.providerId, latest as SignalObservation);
      },
      () => undefined,
    );
    void handle.closed.then((info) => {
      if (probe.handle !== handle) return;
      probe.handle = undefined;
      probe.abort = undefined;
      probe.failures++;
      const why = info.error ? describeError(info.error) : 'the subscription closed';
      record('gap', probe.providerId, `Gap: observations may be missing, ${why}`);
      sync();
    });
  }

  /** Looks at what each handle went through since the last look. */
  function inspect(probe: Probe): void {
    const handle = probe.handle;
    if (!handle) return;
    const id = probe.providerId;
    if (handle.discontinuities > probe.discontinuities) {
      probe.discontinuities = handle.discontinuities;
      record('gap', id, 'Gap: a live batch was lost');
    }
    if (handle.recoveries > probe.recoveries && handle.state === 'live') {
      probe.recoveries = handle.recoveries;
      record('revalidation', id, `Handle revalidated (gateway session ${handle.ack.gatewaySessionId})`);
      if (handle.recoveryError) {
        record('gap', id, `Gap: backfill incomplete, ${handle.recoveryError.message}`);
      } else if (probe.backfill) {
        record('backfill', id, `Backfill complete: ${probe.recovered} recovered observations`);
      } else {
        record('gap', id, 'Gap: observations during the outage were not backfilled (no history)');
      }
      probe.recovered = 0;
    }
  }

  async function releaseAll(): Promise<void> {
    const releases = [...probes.values()].map(async (probe) => {
      const { handle, abort } = probe;
      probe.handle = undefined;
      probe.abort = undefined;
      abort?.abort();
      await handle?.unsubscribe().catch(() => undefined);
    });
    probes.clear();
    await Promise.all(releases);
  }

  // ---- Lifecycle ----------------------------------------------------------------------------------------------------

  function tick(): void {
    for (const probe of probes.values()) inspect(probe);
    if (Date.now() - polledAt >= POLL_MS) void poll();
  }

  function refresh(): void {
    sync();
    void loadSchemas();
    void poll();
  }

  function activate(): void {
    if (active) return;
    active = true;
    timer = setInterval(tick, TICK_MS);
    refresh();
  }

  async function deactivate(): Promise<void> {
    active = false;
    clearInterval(timer);
    timer = undefined;
    await releaseAll();
  }

  watch(
    () => session.connectionState,
    (state, previous) => {
      if (previous === 'connected' && state !== 'connected') {
        wasDisconnected = true;
        record('disconnect', null, `Client connection ${state === 'reconnecting' ? 'lost, reconnecting' : state}`);
      } else if (state === 'connected' && wasDisconnected) {
        wasDisconnected = false;
        record('reconnect', null, 'Client connection restored');
      }
    },
    { flush: 'sync' },
  );

  // A state transition of a source, recorded on that source only.
  watch(healthBySource, (next, previous) => {
    for (const [providerId, health] of next) {
      const before = previous.get(providerId);
      if (!before || !health) continue;
      const from = sourceState(before);
      const to = sourceState(health);
      if (from.kind === to.kind) continue;
      record('source', providerId, `${from.label} → ${to.label}`);
      if (from.kind === 'interrupted' || from.kind === 'silent') {
        const interval = `${formatTimestamp(before.changedAt)} to ${formatTimestamp(health.changedAt)}`;
        record('gap', providerId, `Gap: no observations from ${interval}`);
      }
    }
  });

  watch(
    () => session.catalog,
    () => {
      if (active) void loadSchemas();
    },
  );

  session.extend({
    onCatalog: (catalog, previous) => {
      if (previous && previous.revision !== catalog.revision) {
        schemas.value = new Map();
        void releaseAll().then(sync);
      }
    },
    onReady: () => {
      for (const entry of requests.value) {
        if (entry.open && entry.error) void revalidate(entry);
      }
      if (!active) return;
      for (const probe of probes.values()) probe.failures = 0;
      refresh();
    },
    onStopping: async () => {
      await releaseAll();
      return undefined;
    },
  });

  return {
    cards,
    banner,
    stale,
    gatewayCounts,
    pollError,
    timeline,
    run,
    revalidate,
    loadSchemas,
    activate,
    deactivate,
  };
});
