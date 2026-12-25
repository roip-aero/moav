import { MoavApiError } from '@moav/client';
import type {
  CatalogManifest,
  CommunicationClient,
  OperationDescriptor,
  RequestDetail,
  RequestEvent,
  RequestStatus,
  RequestWatch,
  SchemaViolation,
  SubmitRequest,
} from '@moav/client';
import { defineStore } from 'pinia';
import { computed, ref, shallowRef } from 'vue';
import { APPLICATION_ID } from '../../config';
import { describeError } from '../../format';
import { useSessionStore } from '../../stores/session';
import {
  groupBySource,
  isDefiniteRejection,
  isTerminal,
  keyOf,
  operationKey,
  parseTimeout,
  randomId,
  targetProblem,
} from './model';
import { canonicalText, inputValidator, jsonText, parseInput, seedValue } from './schema';
import type { InputValidator } from './schema';

/** Requests kept in the list. */
export const MAX_TRACKED_REQUESTS = 100;
/** Events kept for the selected request. */
export const MAX_EVENTS = 500;
/** How often a lost watch is replaced and, without one, active requests are read. */
export const TRACK_INTERVAL_MS = 2000;
const MAX_OPERATION_PAGES = 20;
const MAX_EVENT_PAGES = 20;

export interface TrackedRequest {
  readonly requestId: string;
  readonly providerId: string;
  readonly operationId: string;
  readonly operationVersion: number;
  readonly status: RequestStatus;
  readonly revision: string;
  readonly acceptedAt: string;
  /** Absent between acceptance and the first authoritative read. */
  readonly detail?: RequestDetail;
  /** The gateway no longer knows the request. */
  readonly missing?: boolean;
}

export interface Draft {
  text: string;
  entityId: string;
  timeout: string;
  /** The user changed the text, so a later schema load must not overwrite it. */
  edited: boolean;
}

export type SchemaState =
  | { readonly status: 'loading' }
  | {
      readonly status: 'ready';
      readonly schema: unknown;
      /** Absent when the browser cannot apply the schema; the gateway still validates. */
      readonly validate?: InputValidator;
    }
  | { readonly status: 'failed'; readonly error: string };

export type Submission =
  | { readonly kind: 'accepted'; readonly requestId: string; readonly replayed: boolean }
  | { readonly kind: 'rejected'; readonly message: string }
  /** It may or may not have been accepted; submitting the same content again cannot run it twice. */
  | { readonly kind: 'unconfirmed'; readonly message: string };

export interface Problems {
  readonly syntax?: string;
  readonly violations: readonly SchemaViolation[];
  readonly target?: string;
  readonly timeout?: string;
}

interface Prepared {
  readonly body: Omit<SubmitRequest, 'idempotencyKey'>;
  readonly fingerprint: string;
}

/** Correlation of this tab's submissions; it survives a reload so their tracking does too. */
function loadCorrelationId(): string {
  const storageKey = 'moav-demo:operations:correlation';
  try {
    const stored = globalThis.sessionStorage.getItem(storageKey);
    if (stored) return stored;
    const created = `${APPLICATION_ID}:${randomId()}`;
    globalThis.sessionStorage.setItem(storageKey, created);
    return created;
  } catch {
    return `${APPLICATION_ID}:${randomId()}`;
  }
}

/**
 * Operations, their input drafts, submissions and the tracked requests. The store outlives the view, so requests are
 * followed while other workspaces are on screen; it releases its watch when the session stops.
 */
export const useOperationsStore = defineStore('operations', () => {
  const session = useSessionStore();
  const correlationId = loadCorrelationId();

  const operations = shallowRef<readonly OperationDescriptor[]>([]);
  const operationsLoaded = ref(false);
  const operationsError = ref<string | null>(null);
  const selectedKey = ref<string | null>(null);
  const drafts = ref<Record<string, Draft>>({});
  const schemas = shallowRef<Readonly<Record<string, SchemaState>>>({});
  const submissions = shallowRef<Readonly<Record<string, Submission>>>({});
  const submitting = ref<Record<string, boolean>>({});
  /** Idempotency key of the last submission of an operation that was not answered definitely. */
  const pending = shallowRef<Readonly<Record<string, { fingerprint: string; key: string }>>>({});

  const requests = shallowRef<readonly TrackedRequest[]>([]);
  const dropped = ref(0);
  const droppedIds = new Set<string>();
  const selectedRequestId = ref<string | null>(null);
  const events = shallowRef<readonly RequestEvent[]>([]);
  const eventsTruncated = ref(false);
  const eventsError = ref<string | null>(null);
  const cancelErrors = shallowRef<Readonly<Record<string, string>>>({});
  const trackingError = ref<string | null>(null);

  let watch: RequestWatch | undefined;
  let watching: AbortController | undefined;
  let timer: ReturnType<typeof setInterval> | undefined;
  let reconciling: Promise<void> | undefined;
  let catalogRevision: string | undefined;
  let operationLoads = 0;
  let eventLoads = 0;
  let eventsShown = 0;

  const catalog = computed(() => session.catalog);
  const groups = computed(() => groupBySource(operations.value, catalog.value));
  const selected = computed(() => operations.value.find((o) => keyOf(o) === selectedKey.value));
  const selectedRequest = computed(() => requests.value.find((r) => r.requestId === selectedRequestId.value));

  // ---- Operations and drafts ----------------------------------------------------------------------------------------

  async function loadOperations(): Promise<void> {
    const client = session.client();
    if (!client) return;
    const load = ++operationLoads;
    try {
      const all: OperationDescriptor[] = [];
      let cursor: string | undefined;
      for (let page = 0; page < MAX_OPERATION_PAGES; page++) {
        const result = await client.getOperations(cursor ? { cursor } : {});
        all.push(...result.items);
        cursor = result.hasMore ? result.nextCursor : undefined;
        if (!cursor) break;
      }
      if (load !== operationLoads) return;
      operations.value = all;
      operationsLoaded.value = true;
      operationsError.value = null;
      if (selected.value) void loadSchema(selected.value);
      else selectedKey.value = null;
    } catch (error) {
      if (load === operationLoads) operationsError.value = describeError(error);
    }
  }

  function draftOf(key: string): Draft {
    return (drafts.value[key] ??= { text: '', entityId: '', timeout: '', edited: false });
  }

  function select(key: string): void {
    selectedKey.value = key;
    draftOf(key);
    if (selected.value) void loadSchema(selected.value);
  }

  function setSchema(key: string, state: SchemaState): void {
    schemas.value = { ...schemas.value, [key]: state };
  }

  async function loadSchema(operation: OperationDescriptor): Promise<void> {
    const client = session.client();
    const key = keyOf(operation);
    const current = schemas.value[key];
    if (!client || current?.status === 'loading' || current?.status === 'ready') return;
    setSchema(key, { status: 'loading' });
    const revision = catalogRevision;
    try {
      const { schema } = await client.getSchema(
        operation.inputSchema.schemaId,
        operation.inputSchema.version,
        revision ? { catalogRevision: revision } : {},
      );
      if (revision !== catalogRevision) return;
      let validate: InputValidator | undefined;
      try {
        validate = inputValidator(schema);
      } catch {
        validate = undefined;
      }
      setSchema(key, { status: 'ready', schema, ...(validate ? { validate } : {}) });
      const draft = draftOf(key);
      if (!draft.edited) draft.text = jsonText(seedValue(schema));
    } catch (error) {
      if (revision === catalogRevision) setSchema(key, { status: 'failed', error: describeError(error) });
    }
  }

  function edit(key: string, text: string): void {
    const draft = draftOf(key);
    draft.text = text;
    draft.edited = true;
  }

  function reseed(key: string): void {
    const state = schemas.value[key];
    if (state?.status !== 'ready') return;
    const draft = draftOf(key);
    draft.text = jsonText(seedValue(state.schema));
    draft.edited = false;
  }

  /** The submission the draft describes, or what is wrong with it. */
  function inspect(operation: OperationDescriptor): Problems & { readonly prepared?: Prepared } {
    const key = keyOf(operation);
    const draft = drafts.value[key];
    const state = schemas.value[key];
    if (!draft || state?.status !== 'ready') return { violations: [] };
    const parsed = parseInput(draft.text);
    const timeout = parseTimeout(operation, draft.timeout);
    const entityId = operation.target.requirement === 'none' ? '' : draft.entityId;
    const target = targetProblem(operation, catalog.value, entityId);
    const violations = parsed.error === undefined ? (state.validate?.((parsed as { value: unknown }).value) ?? []) : [];
    const problems: Problems = {
      violations,
      ...(parsed.error !== undefined ? { syntax: parsed.error } : {}),
      ...(target ? { target } : {}),
      ...(timeout.error !== undefined ? { timeout: timeout.error } : {}),
    };
    if (parsed.error !== undefined || timeout.error !== undefined || target || violations.length) return problems;
    const input = (parsed as { value: unknown }).value as SubmitRequest['input'];
    const timeoutMs = (timeout as { value: number | undefined }).value;
    const body = {
      providerId: operation.providerId,
      operationId: operation.id,
      operationVersion: operation.version,
      correlationId,
      ...(entityId ? { entityId } : {}),
      ...(timeoutMs === undefined ? {} : { timeoutMs }),
      input,
    };
    return { ...problems, prepared: { body, fingerprint: canonicalText(body) } };
  }

  /** True when submitting the draft again would repeat an unconfirmed submission under its key. */
  function isRetry(operation: OperationDescriptor): boolean {
    const earlier = pending.value[keyOf(operation)];
    return !!earlier && inspect(operation).prepared?.fingerprint === earlier.fingerprint;
  }

  // ---- Submission ---------------------------------------------------------------------------------------------------

  function setSubmission(key: string, submission: Submission): void {
    submissions.value = { ...submissions.value, [key]: submission };
  }

  function forgetKey(key: string): void {
    pending.value = Object.fromEntries(Object.entries(pending.value).filter(([k]) => k !== key));
  }

  async function submit(operation: OperationDescriptor): Promise<void> {
    const key = keyOf(operation);
    if (submitting.value[key]) return;
    const { prepared } = inspect(operation);
    if (!prepared) return;
    const client = session.client();
    if (!client) {
      setSubmission(key, { kind: 'rejected', message: 'The application is not connected to a gateway.' });
      return;
    }
    const earlier = pending.value[key];
    const idempotencyKey = earlier?.fingerprint === prepared.fingerprint ? earlier.key : randomId();
    pending.value = { ...pending.value, [key]: { fingerprint: prepared.fingerprint, key: idempotencyKey } };
    submitting.value[key] = true;
    submissions.value = Object.fromEntries(Object.entries(submissions.value).filter(([k]) => k !== key));
    startTracking();
    try {
      const handle = await client.submit({ ...prepared.body, idempotencyKey });
      const { requestId, status, revision, replayed } = handle.accepted;
      handle.dispose();
      forgetKey(key);
      setSubmission(key, { kind: 'accepted', requestId, replayed });
      upsert({
        requestId,
        providerId: operation.providerId,
        operationId: operation.id,
        operationVersion: operation.version,
        status,
        revision,
        acceptedAt: new Date().toISOString(),
      });
      selectRequest(requestId);
      void read(requestId);
    } catch (error) {
      if (isDefiniteRejection(error)) {
        forgetKey(key);
        setSubmission(key, { kind: 'rejected', message: describeError(error) });
      } else {
        setSubmission(key, { kind: 'unconfirmed', message: describeError(error) });
      }
    } finally {
      submitting.value[key] = false;
    }
  }

  // ---- Tracked requests ---------------------------------------------------------------------------------------------

  /** Adds or advances one request; an older or repeated revision changes nothing. */
  function upsert(next: TrackedRequest): void {
    const current = requests.value.find((r) => r.requestId === next.requestId);
    if (current) {
      const older = BigInt(next.revision) < BigInt(current.revision);
      const repeated = next.revision === current.revision && (!next.detail || !!current.detail);
      if (older || repeated) return;
    }
    const merged = current && !next.detail ? { ...current, ...next } : next;
    const list = current
      ? requests.value.map((r) => (r.requestId === next.requestId ? merged : r))
      : [merged, ...requests.value];
    requests.value = bound(list.sort((a, b) => Date.parse(b.acceptedAt) - Date.parse(a.acceptedAt)));
    if (next.requestId === selectedRequestId.value) void loadEvents(next.requestId);
  }

  /** Keeps the list bounded: the oldest finished requests leave first. */
  function bound(list: TrackedRequest[]): TrackedRequest[] {
    while (list.length > MAX_TRACKED_REQUESTS) {
      let index = list.length - 1;
      for (let i = index; i >= 0; i--) {
        const candidate = list[i];
        if (candidate && isTerminal(candidate.status) && candidate.requestId !== selectedRequestId.value) {
          index = i;
          break;
        }
      }
      const [removed] = list.splice(index, 1);
      if (removed) droppedIds.add(removed.requestId);
      dropped.value = droppedIds.size;
    }
    return list;
  }

  function apply(detail: RequestDetail): void {
    upsert({
      requestId: detail.requestId,
      providerId: detail.providerId,
      operationId: detail.operationId,
      operationVersion: detail.operationVersion,
      status: detail.status,
      revision: detail.revision,
      acceptedAt: detail.acceptedAt,
      detail,
    });
  }

  async function read(requestId: string): Promise<void> {
    const client = session.client();
    if (!client) return;
    try {
      apply(await client.getRequest(requestId));
    } catch (error) {
      if (error instanceof MoavApiError && error.status === 404) {
        requests.value = requests.value.map((r) => (r.requestId === requestId ? { ...r, missing: true } : r));
      }
      // Otherwise the watch or the next reconciliation reads it.
    }
  }

  /** Reads every unfinished request, so nothing missed while disconnected stays stale. */
  function reconcile(): Promise<void> {
    reconciling ??= (async () => {
      for (const request of requests.value.filter((r) => !r.missing && !isTerminal(r.status))) {
        await read(request.requestId);
      }
    })().finally(() => {
      reconciling = undefined;
    });
    return reconciling;
  }

  async function openWatch(client: CommunicationClient): Promise<void> {
    const attempt = new AbortController();
    watching = attempt;
    try {
      const opened = await client.watchRequests({ correlationIds: [correlationId] }, apply, {
        signal: attempt.signal,
      });
      if (watching !== attempt) {
        await opened.dispose();
        return;
      }
      watch = opened;
      trackingError.value = null;
    } catch (error) {
      if (watching === attempt) trackingError.value = describeError(error);
    } finally {
      if (watching === attempt) watching = undefined;
    }
  }

  /** Replaces a missing or ended watch while connected. */
  function ensureWatch(): void {
    const client = session.client();
    if (watch && (watch.state === 'faulted' || watch.state === 'closed')) {
      if (watch.error) trackingError.value = describeError(watch.error);
      void watch.dispose().catch(() => undefined);
      watch = undefined;
    }
    if (!watch && !watching && client?.connectionState === 'connected') {
      void openWatch(client);
    }
  }

  function track(): void {
    ensureWatch();
    if (watch?.state !== 'live') void reconcile();
  }

  function startTracking(): void {
    timer ??= setInterval(track, TRACK_INTERVAL_MS);
    ensureWatch();
  }

  async function stopTracking(): Promise<void> {
    clearInterval(timer);
    timer = undefined;
    watching?.abort();
    watching = undefined;
    const released = watch;
    watch = undefined;
    await released?.dispose();
  }

  function selectRequest(requestId: string): void {
    if (selectedRequestId.value === requestId) return;
    selectedRequestId.value = requestId;
    events.value = [];
    eventsTruncated.value = false;
    eventsError.value = null;
    void loadEvents(requestId);
  }

  async function loadEvents(requestId: string): Promise<void> {
    const client = session.client();
    if (!client) return;
    const load = ++eventLoads;
    try {
      let all: RequestEvent[] = [];
      let cursor: string | undefined;
      let truncated = false;
      for (let page = 0; page < MAX_EVENT_PAGES; page++) {
        const result = await client.getRequestEvents(requestId, cursor ? { cursor } : {});
        all.push(...result.items);
        if (all.length > MAX_EVENTS) {
          all = all.slice(-MAX_EVENTS);
          truncated = true;
        }
        cursor = result.hasMore ? result.nextCursor : undefined;
        if (!cursor) break;
      }
      // Only an answer older than the one shown, or for another selection, is ignored: with a steady stream of progress
      // updates, waiting for the latest load would never show anything.
      if (load < eventsShown || selectedRequestId.value !== requestId) return;
      eventsShown = load;
      events.value = all;
      eventsTruncated.value = truncated || cursor !== undefined;
      eventsError.value = null;
    } catch (error) {
      if (load === eventLoads) eventsError.value = describeError(error);
    }
  }

  function descriptorOf(request: TrackedRequest): OperationDescriptor | undefined {
    const key = operationKey(request.providerId, request.operationId, request.operationVersion);
    return operations.value.find((o) => keyOf(o) === key);
  }

  function canCancel(request: TrackedRequest): boolean {
    return !request.missing && !isTerminal(request.status) && descriptorOf(request)?.cancellable === true;
  }

  async function cancel(requestId: string): Promise<void> {
    const client = session.client();
    const request = requests.value.find((r) => r.requestId === requestId);
    if (!client || !request || !canCancel(request)) return;
    cancelErrors.value = Object.fromEntries(Object.entries(cancelErrors.value).filter(([k]) => k !== requestId));
    try {
      apply(await client.cancelRequest(requestId));
    } catch (error) {
      cancelErrors.value = { ...cancelErrors.value, [requestId]: describeError(error) };
      void read(requestId);
    }
  }

  // ---- Session ------------------------------------------------------------------------------------------------------

  function applyCatalog(manifest: CatalogManifest): void {
    if (manifest.revision === catalogRevision) return;
    catalogRevision = manifest.revision;
    schemas.value = {};
    void loadOperations();
  }

  function ready(): void {
    if (!operationsLoaded.value || operationsError.value) void loadOperations();
    startTracking();
    void reconcile();
    if (selectedRequestId.value) void loadEvents(selectedRequestId.value);
  }

  session.extend({
    onCatalog: applyCatalog,
    onReady: ready,
    onStopping: async () => {
      await stopTracking();
      return undefined;
    },
  });
  // The session may already be up when the workspace is first opened.
  if (session.catalog) applyCatalog(session.catalog);
  if (session.client()) startTracking();

  return {
    correlationId,
    operations,
    operationsLoaded,
    operationsError,
    groups,
    selectedKey,
    selected,
    drafts,
    schemas,
    submissions,
    submitting,
    requests,
    dropped,
    selectedRequestId,
    selectedRequest,
    events,
    eventsTruncated,
    eventsError,
    cancelErrors,
    trackingError,
    loadOperations,
    select,
    edit,
    reseed,
    loadSchema,
    inspect,
    isRetry,
    submit,
    selectRequest,
    descriptorOf,
    canCancel,
    cancel,
  };
});
