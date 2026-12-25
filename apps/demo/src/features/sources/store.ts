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
import { describeError, exactText } from '../../format';
import { useSessionStore } from '../../stores/session';
import { progressOf, useTimelineStore } from '../../stores/timeline';
import type { Progress } from '../../stores/timeline';
import { buildInput, parseFields, simulationControls, sourceState } from './model';
import type { DeclaredControl, Field, FieldValues, SourceState } from './model';

const TICK_MS = 250;
const POLL_MS = 2000;
const REQUEST_LIMIT = 5;
const BACKFILL_MS = 5 * 60 * 1000;
/** How many times in a row a lost subscription is replaced before the source is left unwatched. */
const RESUBSCRIBE_LIMIT = 3;

export interface RequestEntry {
  readonly id: number;
  readonly providerId: string;
  readonly operationId: string;
  readonly kind: string;
  readonly requestId: string | null;
  /** What was sent, to tell requests of one kind apart. */
  readonly input: string;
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
  seen: Progress;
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
  const recorder = useTimelineStore();
  const probes = new Map<string, Probe>();
  /** Open requests that are read again until they have an outcome. */
  const following = new Map<number, ReturnType<typeof setTimeout>>();
  let active = false;
  let timer: ReturnType<typeof setInterval> | undefined;
  let polledAt = 0;
  let sequence = 0;

  const originCounts = shallowRef<readonly OriginCounters[]>([]);
  const gatewayCounts = shallowRef<GatewayCounters | null>(null);
  const pollError = ref<string | null>(null);
  const schemas = shallowRef<ReadonlyMap<string, Schema>>(new Map());
  const requests = shallowRef<readonly RequestEntry[]>([]);
  const lastData = shallowRef<ReadonlyMap<string, string>>(new Map());
  const watchErrors = shallowRef<ReadonlyMap<string, string>>(new Map());
  const watched = shallowRef<ReadonlyMap<string, string>>(new Map());

  function sourceName(providerId: string): string {
    return session.catalog?.sources.find((s) => s.providerId === providerId)?.displayName || providerId;
  }

  function withEntry<T>(map: ReadonlyMap<string, T>, key: string, value: T | undefined): ReadonlyMap<string, T> {
    const next = new Map(map);
    if (value === undefined) next.delete(key);
    else next.set(key, value);
    return next;
  }

  // ---- Cards --------------------------------------------------------------------------------------------------------

  const cards = computed<SourceCard[]>(() => {
    const manifest = session.catalog;
    if (!manifest) return [];
    return manifest.sources.map(({ providerId }) => {
      const health = recorder.healthBySource.get(providerId);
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
      input: '',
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
    const sent = Object.entries(built.input).map(([name, value]) => `${name}: ${exactText(value)}`);
    addRequest({ ...entry, input: [...(entityId ? [`entity: ${entityId}`] : []), ...sent].join(', ') });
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

  function unfollow(id: number): void {
    clearTimeout(following.get(id));
    following.delete(id);
  }

  /**
   * Reads an accepted request again; its ledger entry is authoritative. A request that has no outcome yet is read again
   * until it has one, or a read fails (then "Check status" and the next reconnect take over).
   */
  async function revalidate(entry: RequestEntry): Promise<void> {
    const client = session.client();
    if (!client || !entry.requestId) return;
    unfollow(entry.id);
    const before = requests.value.find((r) => r.id === entry.id)?.status;
    const unknown = !!requests.value.find((r) => r.id === entry.id)?.error;
    try {
      const detail = await client.getRequest(entry.requestId);
      if (session.client() !== client) return;
      settle(entry.id, detail);
      if (unknown || detail.status !== before) {
        recorder.record('request', entry.providerId, `Request ${entry.requestId} revalidated: ${detail.status}`);
      }
      if (!detail.outcome && requests.value.some((r) => r.id === entry.id)) {
        unfollow(entry.id);
        following.set(
          entry.id,
          setTimeout(() => void revalidate(entry), POLL_MS),
        );
      }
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
      recorder.learn(status.sources, false);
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
          seen: progressOf(),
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
    probe.seen = progressOf(handle);
    watchErrors.value = withEntry(watchErrors.value, probe.providerId, undefined);
    if (probe.subscribed) {
      recorder.record(
        'revalidation',
        probe.providerId,
        'Handle revalidated with a new subscription (current state only)',
      );
    }
    probe.subscribed = true;
    handle.onBatch((batch) => {
      if (probe.handle !== handle) return;
      if (batch.recovered) probe.seen.recovered += batch.observations.length;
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
      recorder.record('gap', probe.providerId, `Gap: observations may be missing, ${why}`);
      if (probe.failures > RESUBSCRIBE_LIMIT) {
        watchErrors.value = withEntry(
          watchErrors.value,
          probe.providerId,
          `The subscription ended ${probe.failures} times in a row: ${why}`,
        );
      }
      sync();
    });
  }

  /** Tries again to watch a source that was given up on. */
  function retryWatch(providerId: string): void {
    const probe = probes.get(providerId);
    if (probe) probe.failures = 0;
    watchErrors.value = withEntry(watchErrors.value, providerId, undefined);
    sync();
  }

  /** Looks at what each handle went through since the last look. */
  function inspect(probe: Probe): void {
    if (probe.handle) recorder.inspect(probe.providerId, probe.handle, probe.seen, probe.backfill);
  }

  const held = (): number => [...probes.values()].filter((probe) => probe.handle).length;
  recorder.holding(held);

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
    for (const probe of probes.values()) inspect(probe);
    if (session.started && session.connectionState !== 'connected' && held()) recorder.abandoned('Sources');
    await releaseAll();
  }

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
      for (const id of following.keys()) unfollow(id);
      await releaseAll();
      return undefined;
    },
  });

  return {
    cards,
    stale,
    gatewayCounts,
    pollError,
    timeline: computed(() => recorder.entries),
    since: recorder.since,
    run,
    revalidate,
    retryWatch,
    loadSchemas,
    activate,
    deactivate,
  };
});
