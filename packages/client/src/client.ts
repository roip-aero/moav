import * as requests from './requests.js';
import { Watch, type RequestWatch, type RequestFilter } from './request-watch.js';
import { HealthWatch, type HealthCallback, type HealthSubscription } from './health.js';
import { backfill } from './recovery.js';
import { ObservationCache, type CacheOptions, type SubscribedCache } from './cache.js';
import { selectReports, selectSignals, type StreamSelector } from './catalog.js';
import { compileSchema, type SchemaCheck } from './json-schema.js';
import {
  assertSchema,
  checked,
  checkedSignal,
  matchesSchema,
  reportDescriptor,
  reportGuard,
  signalDescriptor,
  signalGuard,
  type SubscriptionGuard,
  type TypedContract,
  type TypedReportRead,
  type TypedSignalContract,
  type TypedSignalRead,
} from './typed.js';
import { identity } from './history-validation.js';
import type { ReportKey, RecoveryPolicy } from './types.js';
import type { Selection, ReportSubscription } from './subscription.js';
import { HistoryClient } from './history.js';
import { abortReason, delay, linkSignals, raceAbort, throwIfAborted } from './abort.js';
import {
  MoavApiError,
  MoavCompatibilityError,
  MoavConnectionError,
  MoavConnectionLimitError,
  MoavDisposedError,
  MoavError,
  MoavProtocolError,
  MoavSubscriptionError,
  MoavValidationError,
} from './errors.js';
import { asConnectionLimit, createSignalRConnection, HUB_PATH, retryDelay } from './hub.js';
import type { HubConnectionFactory, HubConnectionLike } from './hub.js';
import { APPLICATION_ID_HEADER, RestTransport } from './http.js';
import type { FetchLike, RestRequest, RestResponse, RetryOptions } from './http.js';
import { safeLogger, subscriptionContext, type MoavLogger } from './logger.js';
import { isCompatibleApiVersion, streamKeyToString, SUPPORTED_API_MAJOR } from './presence.js';
import { DEFAULT_BUFFER_CAPACITY, sameAcknowledgement, SubscriptionHandle } from './subscription.js';
import type {
  OverflowPolicy,
  SignalSubscription,
  TypedReportSubscription,
  TypedSignalSubscription,
} from './subscription.js';
import type {
  CatalogManifest,
  CurrentReportsQuery,
  CurrentReportsResult,
  CurrentSignalsQuery,
  CurrentSignalsResult,
  SchemaDescriptor,
  DeliveryMode,
  EntityDescriptor,
  Page,
  QualityPolicy,
  ReportDescriptor,
  SignalDescriptor,
  SignalObservation,
  StreamKey,
  StreamRejection,
  SubscriptionAck,
  SystemInfo,
  ProviderStatus,
  SystemDiagnostics,
  SystemHealth,
} from './types.js';
import {
  checkObservationValue,
  envelopeSubscriptionId,
  streamIdentity,
  validateCatalog,
  validateCurrentReports,
  validateCurrentSignals,
  validateDescriptor,
  validatePage,
  validateProviderStatus,
  validateSchemaDescriptor,
  validateSubscriptionAck,
  validateSystemDiagnostics,
  validateSystemHealth,
  validateSystemInfo,
} from './validate.js';

export interface CommunicationClientOptions {
  /** Gateway base URL, e.g. `http://127.0.0.1:5080`. `/api/v1/...` and `/hubs/v1/communication` are appended. */
  readonly baseUrl: string;
  /** Optional, authority-free caller identity sent as `X-Moav-Application-Id`. */
  readonly applicationId?: string | undefined;
  /** Timeout of one REST attempt in ms. Default 30 000. */
  readonly requestTimeoutMs?: number | undefined;
  /** Retry policy for safe REST calls (GET and the current-state query). Default: 3 attempts. */
  readonly retry?: RetryOptions | undefined;
  /**
   * Optional caller deadline (ms) for one `connect()`. Without it (the default) `connect()` retries transient failures
   * until it succeeds, the attempt is stopped by `disconnect()`/`dispose()`, or the gateway is permanently incompatible
   * (sdk.md "until stopped"). With it, the last failure is reported once the next retry would pass the deadline; 0
   * tries once.
   */
  readonly connectTimeoutMs?: number | undefined;
  /** `fetch` implementation. Defaults to the global `fetch`. */
  readonly fetch?: FetchLike | undefined;
  /** Optional logger; the SDK is silent without one. */
  readonly logger?: MoavLogger | undefined;
  /** Real-time connection factory. Defaults to `@microsoft/signalr` with the lossless JSON protocol. */
  readonly hubConnectionFactory?: HubConnectionFactory | undefined;
  /** Default per-subscription buffer capacity in batches. Default 1024. */
  readonly subscriptionBufferCapacity?: number | undefined;
  /** Enables the subscribed cache with a finite capacity. Off by default. */
  readonly cache?: CacheOptions | undefined;
}

/** Common options of every async method. */
export interface CallOptions {
  readonly signal?: AbortSignal | undefined;
}

export interface CatalogOptions extends CallOptions {
  /** `manifest` (default) omits schemas; `full` includes them. Each view is cached by its own ETag. */
  readonly view?: 'manifest' | 'full' | undefined;
}

export interface SchemaOptions extends CallOptions {
  /** Scopes the lookup to a catalog revision; the gateway serves only the active one. */
  readonly catalogRevision?: string | undefined;
}

export interface DescriptorOptions extends CallOptions {
  readonly providerId?: string | undefined;
}

export interface PageOptions extends CallOptions {
  readonly providerId?: string | undefined;
  /** Server-side descriptor search text. */
  readonly search?: string | undefined;
  /** Page size, 1..500 (gateway default 100). */
  readonly limit?: number | undefined;
  /** Opaque cursor from a previous page. */
  readonly cursor?: string | undefined;
}

export interface IterateOptions extends CallOptions {
  readonly providerId?: string | undefined;
  readonly search?: string | undefined;
  /** Page size used while following cursors. */
  readonly pageSize?: number | undefined;
}

export type SubscribeReportsOptions = Omit<SubscribeSignalsOptions, 'streams'> & {
  readonly streams: readonly ReportKey[];
};
export interface SubscribeSignalsOptions {
  readonly recovery?: RecoveryPolicy | undefined;
  /** Explicit signal stream keys. */
  readonly streams: readonly StreamKey[];
  /** Delivery mode, passed through unchanged. The gateway default for signals is `latest`. */
  readonly delivery?: DeliveryMode | undefined;
  /** Coalescing interval for `latest`. */
  readonly intervalMs?: number | undefined;
  readonly qualityPolicy?: QualityPolicy | undefined;
  /** Receive current state before live batches. Default true. */
  readonly includeSnapshot?: boolean | undefined;
  /** Connection-scoped ID. Generated with `crypto.randomUUID()` when omitted. */
  readonly subscriptionId?: string | undefined;
  /** Buffer capacity of this handle in batches. */
  readonly bufferCapacity?: number | undefined;
  /** Overflow policy of this handle. Default `dropOldest`. */
  readonly overflowPolicy?: OverflowPolicy | undefined;
  /**
   * Aborting before the acknowledgement rejects with `signal.reason` and releases any later acceptance. Aborting after
   * it unsubscribes the handle, so the signal bounds the subscription's lifetime.
   */
  readonly signal?: AbortSignal | undefined;
}

/** `disconnected` → `connecting` → `connected` (⇄ `reconnecting`) → `disconnected`; `disposed` is final. */
export type ConnectionState = 'disconnected' | 'connecting' | 'connected' | 'reconnecting' | 'disposed';

type CancelledRoute = Pick<SubscriptionHandle, 'wireId' | 'subscriptionId'>;
type Route = SubscriptionHandle | CancelledRoute;

const DEFAULT_TIMEOUT_MS = 30_000;
const DEFAULT_RETRY: Required<RetryOptions> = { maxAttempts: 3, baseDelayMs: 250, maxDelayMs: 10_000 };

/** One shared connection attempt. Teardown aborts `controller` and stops `connection` (the pending transport). */
interface ConnectAttempt {
  readonly controller: AbortController;
  connection: HubConnectionLike | undefined;
  /** Set when the attempt's transport started reconnecting before it was committed (its session read may be stale). */
  interrupted: boolean;
  /** Set when the gateway closed the attempt's transport for its connection limit before it was committed. */
  refused?: MoavConnectionLimitError | undefined;
  promise: Promise<void>;
}

/**
 * Moav gateway client: REST discovery and current state, plus explicit real-time subscriptions. No global state;
 * create one per gateway and dispose it when done.
 */
export class CommunicationClient {
  readonly baseUrl: string;
  readonly applicationId: string | undefined;

  readonly history: HistoryClient;
  readonly #rest: RestTransport;
  readonly #logger: MoavLogger | undefined;
  readonly #factory: HubConnectionFactory;
  readonly #bufferCapacity: number;
  readonly #connectTimeoutMs: number | undefined;
  readonly #lifetime = new AbortController();
  readonly #catalogCache = new Map<string, { etag: string; manifest: CatalogManifest }>();
  #catalogEpoch = 0;
  #catalogRevision: string | undefined;
  #adapterInstanceId: string | undefined;
  /** Signal descriptors of the most recently fetched catalog, keyed by provider and signal. */
  #descriptors:
    | {
        readonly revision: string;
        readonly adapterInstanceId: string;
        readonly signals: ReadonlyMap<string, SignalDescriptor>;
      }
    | undefined;
  /** Shared lazy catalog fetch for value validation. */
  #descriptorLoad: Promise<void> | undefined;
  #unverified = 0;
  readonly #cache: ObservationCache | undefined;
  /** Immutable schemas, shared while loading. Cleared with the catalog. */
  readonly #schemas = new Map<string, Promise<SchemaDescriptor>>();
  readonly #checks = new WeakMap<SchemaDescriptor, SchemaCheck>();
  readonly #routes = new Map<string, Route>();
  readonly #subscriptions = new Map<string, SubscriptionHandle>();
  /** Handles whose gateway release is in flight (routing is kept until it is confirmed). */
  readonly #releasing = new Set<Route>();
  #state: ConnectionState = 'disconnected';
  #connection: HubConnectionLike | undefined;
  /** Gateway session of the current connection (from /system/info at connect). */
  #gatewaySessionId: string | undefined;
  #attempt: ConnectAttempt | undefined;
  /** Shared by connect() callers while an existing connection is reconnecting or being re-verified. */
  #reconnectWait: Deferred | undefined;
  /** Aborts the current post-reconnect verification; replaced (superseding the old one) on every reconnect event. */
  #verification: AbortController | undefined;
  /** In-flight transport stops, shared by every caller that needs the same connection stopped. */
  readonly #stopping = new Map<HubConnectionLike, Promise<void>>();
  /** Connections whose stop() failed while the transport still reported itself connected. */
  readonly #unstopped = new Set<HubConnectionLike>();
  #disposing: Promise<void> | undefined;

  constructor(options: CommunicationClientOptions) {
    if (typeof options.baseUrl !== 'string') {
      throw new TypeError('baseUrl is required.');
    }
    if (
      options.applicationId !== undefined &&
      !/^[\x21-\x7e](?:[\x20-\x7e]*[\x21-\x7e])?$/.test(options.applicationId)
    ) {
      throw new TypeError('applicationId must be a non-blank, printable ASCII header value.');
    }
    const fetchImpl = options.fetch ?? (typeof fetch === 'function' ? fetch.bind(globalThis) : undefined);
    if (!fetchImpl) {
      throw new TypeError('No fetch implementation is available; pass options.fetch.');
    }
    const timeout = options.requestTimeoutMs ?? DEFAULT_TIMEOUT_MS;
    if (!(timeout > 0)) {
      throw new RangeError('requestTimeoutMs must be positive.');
    }
    this.baseUrl = options.baseUrl.replace(/\/+$/, '');
    this.applicationId = options.applicationId;
    this.#logger = safeLogger(options.logger);
    this.#factory = options.hubConnectionFactory ?? createSignalRConnection;
    this.#bufferCapacity = options.subscriptionBufferCapacity ?? DEFAULT_BUFFER_CAPACITY;
    this.#requestTimeoutMs = timeout;
    this.#connectTimeoutMs = options.connectTimeoutMs === undefined ? undefined : Math.max(0, options.connectTimeoutMs);
    this.#rest = new RestTransport({
      baseUrl: this.baseUrl,
      fetch: fetchImpl,
      requestTimeoutMs: timeout,
      applicationId: options.applicationId,
      retry: { ...DEFAULT_RETRY, ...definedOnly(options.retry) },
      random: Math.random,
      logger: this.#logger,
    });
    this.history = new HistoryClient(this.#rest, this.#lifetime.signal, this.#inspect);
    this.#cache = options.cache
      ? new ObservationCache(options.cache.capacity, () => this.#state === 'connected')
      : undefined;
  }

  /**
   * The subscribed cache, when enabled: the latest delivered observation of subscribed streams, with provenance and
   * staleness. It is never consulted by the query and read methods, which are always authoritative.
   */
  get cache(): SubscribedCache | undefined {
    return this.#cache;
  }

  /** Real-time connection state. REST works in every state except `disposed`. */
  get connectionState(): ConnectionState {
    return this.#state;
  }

  readonly #listeners = new Set<(state: ConnectionState) => void>();

  /** Observe future transitions in order, asynchronously. Returns an idempotent removal function. */
  onConnectionStateChange(listener: (state: ConnectionState) => void): () => void {
    if (this.#isDisposed()) throw new MoavDisposedError();
    const notify = (state: ConnectionState) => listener(state);
    this.#listeners.add(notify);
    return () => {
      this.#listeners.delete(notify);
    };
  }

  #setState(state: ConnectionState): void {
    if (state === this.#state) return;
    this.#state = state;
    for (const notify of this.#listeners) {
      void Promise.resolve()
        .then(() => {
          if (this.#listeners.has(notify)) return notify(state);
        })
        .catch((error: unknown) => this.#logger?.error?.(`moav: connection listener failed: ${describe(error)}`));
    }
    if (state === 'disposed') queueMicrotask(() => this.#listeners.clear());
  }

  /**
   * Observations (REST current state, snapshots and live batches) whose signal descriptor was unavailable (no catalog,
   * another catalog revision, or a signal missing from it), so only their structure was validated.
   */
  get unverifiedObservations(): number {
    return this.#unverified;
  }

  /** Number of subscription handles routed on the current connection (pending or live). */
  get activeSubscriptionCount(): number {
    return this.#subscriptions.size + this.#watches.size + this.#health.size;
  }

  // ---- REST ---------------------------------------------------------------------------------------------------------

  /** `GET /api/v1/system/info`. */
  async getSystemInfo(options: CallOptions = {}): Promise<SystemInfo> {
    const body = await this.#send({ method: 'GET', path: 'system/info', idempotent: true }, options);
    return validateSystemInfo(body, 'GET system/info');
  }

  /** `GET /api/v1/system/health`: aggregate, component and source health. */
  async getSystemHealth(options: CallOptions = {}): Promise<SystemHealth> {
    const body = await this.#send({ method: 'GET', path: 'system/health', idempotent: true }, options);
    return validateSystemHealth(body, 'GET system/health');
  }

  /** `GET /api/v1/system/provider`: the configured adapter and its sources. */
  async getProviderStatus(options: CallOptions = {}): Promise<ProviderStatus> {
    const body = await this.#send({ method: 'GET', path: 'system/provider', idempotent: true }, options);
    return validateProviderStatus(body, 'GET system/provider');
  }

  /** `GET /api/v1/system/diagnostics`: operational counters. */
  async getSystemDiagnostics(options: CallOptions = {}): Promise<SystemDiagnostics> {
    const body = await this.#send({ method: 'GET', path: 'system/diagnostics', idempotent: true }, options);
    return validateSystemDiagnostics(body, 'GET system/diagnostics');
  }

  readonly #health = new Set<HealthWatch>();

  /**
   * Subscribes to health on the shared connection and resolves once the gateway accepted. The current state follows
   * through `callback`. Requires `connect()` first. Aborting `signal` rejects a pending call, and afterwards
   * unsubscribes the handle.
   */
  async subscribeHealth(callback: HealthCallback, { signal }: CallOptions = {}): Promise<HealthSubscription> {
    this.#ensureNotDisposed();
    throwIfAborted(signal);
    const connection = this.#connection;
    const session = this.#gatewaySessionId;
    if (!connection || this.#state !== 'connected' || !session)
      throw new MoavConnectionError('Call connect() before subscribing to health.');
    const watch: HealthWatch = new HealthWatch(
      {
        hub: connection,
        read: (read) => this.getSystemHealth({ signal: read }),
        timeoutMs: this.#requestTimeoutMs,
        logger: this.#logger,
        remove: () => this.#health.delete(watch),
      },
      callback,
      signal,
    );
    this.#health.add(watch);
    const id = randomId();
    try {
      await watch.start(id, session);
      throwIfAborted(signal);
      return watch;
    } catch (error) {
      let failure: unknown;
      if (signal?.aborted) failure = abortReason(signal);
      else if (this.#isDisposed()) failure = new MoavDisposedError();
      else if (watch.state === 'closed')
        failure = new MoavConnectionError('The connection closed before the health subscription was accepted.');
      else failure = error instanceof MoavError ? error : this.#mapInvokeError(error, id, connection);
      watch.fail(failure);
      throw failure;
    }
  }

  /**
   * `GET /api/v1/catalog`, revalidated with `If-None-Match`; a 304 returns the cached manifest. Rejects with
   * `MoavCompatibilityError` (and caches nothing) when the catalog's API major is not 1. The signal descriptors of the
   * returned catalog are used to validate value representations.
   */
  async getCatalog(options: CatalogOptions = {}): Promise<CatalogManifest> {
    const epoch = this.#catalogEpoch;
    const view = options.view ?? 'manifest';
    const cached = this.#catalogCache.get(view);
    const request: RestRequest = {
      method: 'GET',
      path: 'catalog',
      idempotent: true,
      ...(view === 'full' ? { query: { view: 'full' } } : {}),
      ...(cached ? { headers: { 'If-None-Match': cached.etag } } : {}),
    };
    const response = await this.#sendRaw(request, options);
    if (response.status === 304) {
      if (!cached) {
        throw new MoavApiError(304, undefined, 'The gateway answered 304 Not Modified without a cached catalog.');
      }
      if (this.#isCurrentCatalog(epoch, cached.manifest)) this.#useDescriptors(cached.manifest);
      return cached.manifest;
    }
    const body = response.body;
    const version = body && typeof body === 'object' && 'apiVersion' in body ? body.apiVersion : undefined;
    if (typeof version === 'string' && !isCompatibleApiVersion(version)) {
      if (epoch === this.#catalogEpoch) this.#catalogCache.delete(view);
      throw new MoavCompatibilityError(version, SUPPORTED_API_MAJOR);
    }
    const manifest = validateCatalog(body, 'GET catalog');
    if (!this.#isCurrentCatalog(epoch, manifest)) return manifest;
    this.#useDescriptors(manifest);
    const etag = response.headers.get('ETag');
    if (etag) {
      this.#catalogCache.set(view, { etag, manifest });
    } else {
      this.#catalogCache.delete(view);
    }
    return manifest;
  }

  async getOperations({ signal, ...query }: requests.OperationQuery & CallOptions = {}) {
    return requests.requestPage(
      'operations',
      await this.#send({ method: 'GET', path: 'operations', query, idempotent: true }, { signal }),
    );
  }
  async getOperation(id: string, { signal, providerId }: CallOptions & { providerId?: string } = {}) {
    const descriptor = requests.operation(
      await this.#send(
        { method: 'GET', path: 'operations/' + encodeURIComponent(id), query: { providerId }, idempotent: true },
        { signal },
      ),
    );
    if (descriptor.id !== id || (providerId !== undefined && descriptor.providerId !== providerId))
      throw new MoavProtocolError('Operation', '$', 'unexpected operation');
    return descriptor;
  }
  async submit(body: requests.SubmitRequest, options: CallOptions = {}) {
    const submission = {
      ...body,
      ...(this.applicationId && body.applicationId === undefined ? { applicationId: this.applicationId } : {}),
    };
    const serializedBody = requests.encode(submission);
    const response = await this.#sendRaw(
      {
        method: 'POST',
        path: 'requests',
        serializedBody,
        idempotent: typeof submission.idempotencyKey === 'string' && !!submission.idempotencyKey.trim(),
      },
      options,
    );
    throwIfAborted(this.#lifetime.signal);
    return requests.handle(this, requests.acceptance(response.body, response.status), this.#lifetime.signal);
  }
  async execute(body: requests.SubmitRequest, options: CallOptions = {}) {
    const handle = await this.submit(body, options);
    try {
      return await handle.wait(options);
    } finally {
      handle.dispose();
    }
  }
  async getRequest(id: string, options: CallOptions = {}) {
    return requests.detail(
      await this.#send({ method: 'GET', path: 'requests/' + encodeURIComponent(id), idempotent: true }, options),
      id,
    );
  }
  async cancelRequest(id: string, options: CallOptions = {}) {
    return requests.detail(
      await this.#send(
        { method: 'POST', path: 'requests/' + encodeURIComponent(id) + '/cancel', idempotent: true },
        options,
      ),
      id,
    );
  }
  async listRequests({ signal, ...query }: requests.RequestQuery & CallOptions = {}) {
    return requests.requestPage(
      'requests',
      await this.#send({ method: 'GET', path: 'requests', query, idempotent: true }, { signal }),
    );
  }
  async getRequestEvents(id: string, { signal, ...query }: requests.EventQuery & CallOptions = {}) {
    return requests.requestPage(
      'events',
      await this.#send(
        { method: 'GET', path: 'requests/' + encodeURIComponent(id) + '/events', query, idempotent: true },
        { signal },
      ),
      id,
    );
  }

  readonly #requestTimeoutMs: number;
  readonly #watches = new Set<Watch>();
  async watchRequests(
    filter: RequestFilter,
    callback: (detail: requests.RequestDetail) => void | Promise<void>,
    { signal }: CallOptions = {},
  ): Promise<RequestWatch> {
    this.#ensureNotDisposed();
    throwIfAborted(signal);
    if (!this.#connection || this.#state !== 'connected' || !this.#gatewaySessionId)
      throw new MoavConnectionError('Call connect() before watching requests.');
    const watch = new Watch(
      this,
      this.#connection,
      filter,
      callback,
      this.#requestTimeoutMs,
      () => this.#watches.delete(watch),
      signal,
    );
    this.#watches.add(watch);
    try {
      await watch.start(randomId(), this.#gatewaySessionId);
      return watch;
    } catch (error) {
      watch.fail(error);
      throw error;
    }
  }

  /** One page of `GET /api/v1/signals`. */
  getSignals(options: PageOptions = {}): Promise<Page<SignalDescriptor>> {
    return this.#page('signals', options);
  }

  /** All signal descriptors, following cursors. */
  signals(options: IterateOptions = {}): AsyncGenerator<SignalDescriptor, void, undefined> {
    return this.#iterate('signals', options);
  }

  /** One page of `GET /api/v1/entities`. */
  getEntities(options: PageOptions = {}): Promise<Page<EntityDescriptor>> {
    return this.#page('entities', options);
  }

  /** All entity descriptors, following cursors. */
  entities(options: IterateOptions = {}): AsyncGenerator<EntityDescriptor, void, undefined> {
    return this.#iterate('entities', options);
  }

  /** One page of `GET /api/v1/reports`. */
  getReports(options: PageOptions = {}): Promise<Page<ReportDescriptor>> {
    return this.#page('reports', options);
  }

  /** All report descriptors, following cursors. */
  reports(options: IterateOptions = {}): AsyncGenerator<ReportDescriptor, void, undefined> {
    return this.#iterate('reports', options);
  }

  /**
   * `POST /api/v1/current/signals/query`: authoritative current state of explicit streams. Invalid streams fail the
   * whole query with a `MoavApiError` whose `rejections` lists every invalid stream. Safe to retry.
   */
  async queryCurrentSignals(streams: readonly StreamKey[], options: CallOptions = {}): Promise<CurrentSignalsResult> {
    const epoch = this.#catalogEpoch;
    const keys = streams.map(wireKey);
    const body = await this.#send(
      {
        method: 'POST',
        path: 'current/signals/query',
        body: { streams: keys } satisfies CurrentSignalsQuery,
        idempotent: true,
      },
      options,
    );
    const result = validateCurrentSignals(body);
    this.#observeRevision(epoch, result);
    await this.#ensureDescriptors(options.signal);
    this.#checkCurrentSignals(result, keys);
    return result;
  }

  /**
   * `POST /api/v1/current/reports/query`: authoritative current reports of explicit streams, including unavailable
   * ones. Payloads are `unknown`; use `readReport` for a schema-validated typed value. Safe to retry.
   */
  async queryCurrentReports(streams: readonly ReportKey[], options: CallOptions = {}): Promise<CurrentReportsResult> {
    const epoch = this.#catalogEpoch;
    const keys = streams.map(wireReportKey);
    const body = await this.#send(
      {
        method: 'POST',
        path: 'current/reports/query',
        body: { streams: keys } satisfies CurrentReportsQuery,
        idempotent: true,
      },
      options,
    );
    const result = validateCurrentReports(body);
    this.#observeRevision(epoch, result);
    checkCurrentReports(result, keys);
    return result;
  }

  /** `GET /api/v1/schemas/{schemaId}/versions/{version}`, fetched on first use and cached. */
  async getSchema(schemaId: string, version: number, options: SchemaOptions = {}): Promise<SchemaDescriptor> {
    this.#ensureNotDisposed();
    throwIfAborted(options.signal);
    const key = JSON.stringify([schemaId, version, options.catalogRevision]);
    let load = this.#schemas.get(key);
    if (!load) {
      // Shared by concurrent callers, so no single caller's signal cancels it.
      load = this.#send(
        {
          method: 'GET',
          path: `schemas/${encodeURIComponent(schemaId)}/versions/${version}`,
          query: { revision: options.catalogRevision },
          idempotent: true,
        },
        {},
      ).then((body) => {
        const schema = validateSchemaDescriptor(body);
        if (schema.schemaId !== schemaId || schema.version !== version)
          throw new MoavProtocolError('SchemaDescriptor', '$', 'unexpected schema');
        return schema;
      });
      this.#schemas.set(key, load);
      const shared = load;
      shared.catch(() => {
        if (this.#schemas.get(key) === shared) this.#schemas.delete(key);
      });
    }
    return raceAbort(load, options.signal);
  }

  getSignal(id: string, options: DescriptorOptions = {}): Promise<SignalDescriptor> {
    return this.#descriptor('signals', id, options);
  }

  getReport(id: string, options: DescriptorOptions = {}): Promise<ReportDescriptor> {
    return this.#descriptor('reports', id, options);
  }

  /** Entity IDs are local to a source, so `providerId` is required. */
  getEntity(id: string, options: DescriptorOptions & { readonly providerId: string }): Promise<EntityDescriptor> {
    return this.#descriptor('entities', id, options);
  }

  /** Explicit signal stream keys matching a selector, resolved from the catalog. */
  async resolveSignals(selector: StreamSelector = {}, options: CallOptions = {}): Promise<StreamKey[]> {
    return selectSignals(await this.getCatalog(options), selector);
  }

  /** Explicit report stream keys matching a selector, resolved from the catalog. */
  async resolveReports(selector: StreamSelector = {}, options: CallOptions = {}): Promise<ReportKey[]> {
    return selectReports(await this.getCatalog(options), selector);
  }

  /** Authoritative typed read of one signal. Mismatches are outcomes; an invalid payload throws. */
  async readSignal<T>(
    key: StreamKey,
    contract: TypedSignalContract<T>,
    options: CallOptions = {},
  ): Promise<TypedSignalRead<T>> {
    const catalog = await this.getCatalog(options);
    const signal = signalDescriptor(catalog, key.providerId, key.signalId);
    const report = signal && reportDescriptor(catalog, key.providerId, signal.reportId);
    if (signal && signal.valueType !== contract.valueType) {
      return { outcome: 'typeMismatch', actualType: signal.valueType };
    }
    if (report && !matchesSchema(contract, report)) {
      return { outcome: 'schemaMismatch', actualVersion: report.schemaVersion, actualSchemaId: report.schemaId };
    }
    const result = await this.queryCurrentSignals([key], options);
    if (!report) throw new MoavValidationError('typed signal', '', 'the stream is not in the catalog');
    const state = result.items[0];
    const latest = state?.latest;
    if (!latest) return { outcome: 'unavailable' };
    // A value recorded under another catalog revision has no verifiable schema version.
    const last = state.lastValid;
    if (latest.catalogRevision !== catalog.revision || (last && last.catalogRevision !== catalog.revision))
      return { outcome: 'schemaMismatch' };
    if (latest.availability === 'present') {
      return { outcome: 'value', value: checkedSignal(contract, latest), observation: latest };
    }
    return {
      outcome: latest.availability,
      observation: latest,
      ...(last ? { lastValid: checkedSignal(contract, last) } : {}),
    };
  }

  /** Authoritative typed read of one report, validated against its versioned JSON Schema and the runtime validator. */
  async readReport<T>(
    key: ReportKey,
    contract: TypedContract<T>,
    options: CallOptions = {},
  ): Promise<TypedReportRead<T>> {
    const catalog = await this.getCatalog(options);
    const report = reportDescriptor(catalog, key.providerId, key.reportId);
    if (report && !matchesSchema(contract, report)) {
      return { outcome: 'schemaMismatch', actualVersion: report.schemaVersion, actualSchemaId: report.schemaId };
    }
    const check =
      report && (await this.#schemaCheck(report, { signal: options.signal, catalogRevision: catalog.revision }));
    const result = await this.queryCurrentReports([key], options);
    if (!check) throw new MoavValidationError('typed report', '', 'the stream is not in the catalog');
    const observation = result.items[0]?.latest;
    if (!observation) return { outcome: 'unavailable' };
    if (observation.catalogRevision !== catalog.revision) return { outcome: 'schemaMismatch' };
    if (observation.schemaVersion !== contract.schemaVersion) {
      return { outcome: 'schemaMismatch', actualVersion: observation.schemaVersion };
    }
    assertSchema(check, observation.data, 'typed report');
    return { outcome: 'value', value: checked(contract, observation.data, 'typed report'), observation };
  }

  // ---- Real-time ----------------------------------------------------------------------------------------------------

  /**
   * Starts the real-time connection after checking API compatibility (`MoavCompatibilityError` when the major differs).
   * Transient failures (network, 5xx, transport start) are retried immediately, then after about 1, 2, 5, 10 and 30 s
   * and every 30 s after that (jittered, never above 30 s), until it succeeds, `disconnect()`/`dispose()` stops it, the
   * gateway answers a permanent error (incompatible API, other 4xx, protocol violation), or the optional
   * `connectTimeoutMs` deadline passes. Concurrent calls share one attempt. While connected it resolves at once;
   * while the connection is reconnecting (or re-verifying `/system/info` after a reconnect) every caller shares that
   * wait, which resolves when the connection is verified again and rejects if it is stopped. Aborting `signal` only
   * stops this caller from waiting.
   */
  connect(options: CallOptions = {}): Promise<void> {
    try {
      this.#ensureNotDisposed();
      throwIfAborted(options.signal);
    } catch (error) {
      return Promise.reject(error);
    }
    if (this.#connection) {
      if (this.#state === 'connected') {
        return Promise.resolve();
      }
      this.#reconnectWait ??= deferred();
      return raceAbort(this.#reconnectWait.promise, options.signal);
    }
    this.#attempt ??= this.#startAttempt();
    return raceAbort(this.#attempt.promise, options.signal);
  }

  /**
   * Subscribes to explicit signal streams. Resolves with a live handle once the gateway acknowledges; rejects with
   * `MoavSubscriptionError` (code plus per-stream `rejections`) when the request is rejected, `MoavProtocolError` when
   * the confirmation is malformed or does not match the request, `MoavConnectionError` when not connected, or
   * `signal.reason` when aborted. Requires `connect()` first. Whenever the call fails after the gateway accepted (by the
   * `SubscriptionAck` event or the invocation result), that acceptance is released exactly once.
   */
  subscribeSignals(options: SubscribeSignalsOptions): Promise<SignalSubscription> {
    return this.#subscribe(options, false) as Promise<SignalSubscription>;
  }
  subscribeReports(options: SubscribeReportsOptions): Promise<ReportSubscription> {
    return this.#subscribe(options, true) as Promise<ReportSubscription>;
  }

  /**
   * `subscribeSignals` for one logical type and schema version. Every stream is verified before subscribing, and every
   * value before it reaches a snapshot, callback or iterator. A violation faults the handle with
   * `MoavValidationError`.
   */
  async subscribeTypedSignals<T>(
    options: SubscribeSignalsOptions,
    contract: TypedSignalContract<T>,
  ): Promise<TypedSignalSubscription<T>> {
    const guard = signalGuard(contract);
    guard.verify(await this.getCatalog({ signal: options.signal }), options.streams);
    return (await this.#subscribe(options, false, guard)) as unknown as TypedSignalSubscription<T>;
  }

  /** `subscribeReports` with strict JSON Schema and runtime validation of every payload before delivery. */
  async subscribeTypedReports<T>(
    options: SubscribeReportsOptions,
    contract: TypedContract<T>,
  ): Promise<TypedReportSubscription<T>> {
    const catalog = await this.getCatalog({ signal: options.signal });
    const first = options.streams[0];
    const report = first && reportDescriptor(catalog, first.providerId, first.reportId);
    if (!report || !matchesSchema(contract, report)) {
      throw new MoavValidationError('typed report', '', 'no stream matches the requested schema (schema mismatch)');
    }
    const guard = reportGuard(
      contract,
      report.schemaId,
      await this.#schemaCheck(report, { signal: options.signal, catalogRevision: catalog.revision }),
    );
    guard.verify(catalog, options.streams);
    return (await this.#subscribe(options, true, guard)) as unknown as TypedReportSubscription<T>;
  }

  async #schemaCheck(report: ReportDescriptor, options: SchemaOptions): Promise<SchemaCheck> {
    const schema = await this.getSchema(report.schemaId, report.schemaVersion, options);
    let check = this.#checks.get(schema);
    if (!check) {
      try {
        check = compileSchema(schema.schema);
      } catch (error) {
        throw new MoavValidationError('typed report', '', `schema ${schema.schemaId} cannot be applied`, {
          cause: error,
        });
      }
      this.#checks.set(schema, check);
    }
    return check;
  }

  async #subscribe(options: Selection, reports: boolean, guard?: SubscriptionGuard) {
    this.#ensureNotDisposed();
    const { signal } = options;
    throwIfAborted(signal);
    const connection = this.#connection;
    if (!connection || this.#state !== 'connected') {
      throw new MoavConnectionError('The real-time connection is not established. Call connect() first.');
    }
    if (!Array.isArray(options.streams) || options.streams.length === 0) {
      throw new TypeError('streams must list at least one stream key.');
    }
    const recovery = options.recovery;
    if (typeof recovery === 'object' && (!Number.isSafeInteger(recovery.durationMs) || recovery.durationMs <= 0))
      throw new RangeError('durationMs must be a positive integer');
    const baseline =
      typeof recovery === 'object'
        ? (recovery.after ?? (await this.history.availability(undefined, { signal })).committedPosition)
        : undefined;
    // Descriptors for value validation must be at hand before events can arrive (routing is synchronous).
    await this.#ensureDescriptors(signal);
    throwIfAborted(signal);
    this.#ensureNotDisposed();
    if (this.#connection !== connection || this.#state !== 'connected') {
      throw new MoavConnectionError('The real-time connection was lost before the subscription was sent.');
    }
    const wireId = randomId();
    const subscriptionId = options.subscriptionId ?? wireId;
    if (this.#subscriptions.has(subscriptionId)) {
      throw new MoavSubscriptionError(
        'DUPLICATE_SUBSCRIPTION',
        `Subscription '${subscriptionId}' already exists on this client.`,
        subscriptionId,
      );
    }
    const includeSnapshot = options.includeSnapshot ?? true;
    const session = this.#gatewaySessionId;
    const handle = new SubscriptionHandle({
      wireId,
      subscriptionId,
      includeSnapshot,
      bufferCapacity: options.bufferCapacity ?? this.#bufferCapacity,
      overflowPolicy: options.overflowPolicy ?? 'dropOldest',
      release: (h) => this.#releaseOnServer(connection, h),
      logger: this.#logger,
      gatewaySessionId: session,
      selection: copySelection(options),
      reports,
      update: (h, o) => this.#update(connection, h, o),
      inspect: this.#inspect,
      cache: this.#cache,
      guard,
    });
    // Route events by the client-generated ID before invoking: the SubscriptionAck event, snapshot events and live
    // batches can all arrive before the invocation result.
    this.#subscriptions.set(subscriptionId, handle);
    this.#routes.set(wireId, handle);

    handle.checkpoint = baseline;
    const request = requestFor(handle.selection, wireId, includeSnapshot);
    let invocation: Promise<unknown> | undefined;

    let result: unknown;
    try {
      invocation = connection.invoke<unknown>(reports ? 'SubscribeReports' : 'SubscribeSignals', request);
      result = await raceAbort(invocation, signal);
    } catch (error) {
      if (invocation && signal?.aborted) {
        // Cancellation is decided by the signal, whatever its reason (custom error, TimeoutError, ...).
        throw this.#cancelSubscribe(connection, handle, invocation, signal);
      }
      const mapped = this.#mapInvokeError(error, subscriptionId, connection);
      this.#abandon(connection, handle, undefined, mapped);
      throw mapped;
    }
    if (signal?.aborted) {
      // The abort landed after the result but before this continuation ran: the result is known, so release it now.
      throw this.#cancelSubscribe(connection, handle, Promise.resolve(result), signal);
    }

    let ack: SubscriptionAck;
    try {
      ack = validateSubscriptionAck(result, reports);
      checkConfirmation(ack, wireId, session, handle);
    } catch (error) {
      this.#abandon(connection, handle, result, error as Error);
      throw error;
    }

    if (handle.isTerminal) {
      // Disconnected, interrupted, closed by a delivery gap or faulted before the invocation returned.
      const error =
        handle.closeError ??
        new MoavConnectionError(`The connection ended before subscription '${subscriptionId}' was acknowledged.`);
      this.#abandon(connection, handle, ack, error);
      throw error;
    }
    if (!ack.accepted) {
      const error = rejectionError(subscriptionId, ack.rejections);
      this.#abandon(connection, handle, ack, error);
      throw error;
    }

    // The gateway sends the event before completing the invocation. Completion is the deadline.
    if (!handle.isAcknowledged) {
      const error = new MoavProtocolError('SubscribeSignals result', '$', 'accepted without a SubscriptionAck event');
      this.#abandon(connection, handle, ack, error);
      throw error;
    }
    if (signal) {
      // No await since the check above, so the signal cannot have aborted in between.
      const onAbort = (): void => {
        handle.unsubscribe().catch(() => undefined);
      };
      signal.addEventListener('abort', onAbort, { once: true });
      void handle.closed.then(() => signal.removeEventListener('abort', onAbort));
    }
    handle.established = true;
    void handle.closed.then(() => {
      if (!this.#releasing.has(handle)) this.#forget(handle);
    });
    return handle;
  }

  /**
   * Stops the real-time connection (including an attempt still starting) and closes every subscription handle. Resolves
   * once every outstanding transport stop has settled; rejects with `MoavConnectionError` if a transport could not be
   * stopped and still reports itself connected. REST keeps working and `connect()` starts a fresh attempt.
   */
  async disconnect(options: CallOptions = {}): Promise<void> {
    this.#ensureNotDisposed();
    await raceAbort(this.#disconnect(), options.signal);
  }

  /**
   * Disposes the client: aborts in-flight REST calls and connection attempts, stops the connection, closes every handle,
   * and resolves only after every transport stop (including ones started earlier by `disconnect()` or a failed
   * `Unsubscribe`) has settled. Rejects with `MoavConnectionError` if a transport could not be stopped and still reports
   * itself connected. Concurrent calls share cleanup. A later call retries failed stops. Other methods reject with
   * `MoavDisposedError`.
   */
  dispose(): Promise<void> {
    if (!this.#disposing) {
      this.#setState('disposed');
      this.#lifetime.abort(new MoavDisposedError());
      // Handles are detached synchronously, so the cache is empty from here on.
      const teardown = this.#disconnect();
      this.#cache?.clear();
      this.#schemas.clear();
      this.#disposing = teardown.then(
        () => {
          this.#catalogCache.clear();
        },
        (error: unknown) => {
          if (this.#unstopped.size) this.#disposing = undefined;
          throw error;
        },
      );
    }
    return this.#disposing;
  }

  // ---- Internals ----------------------------------------------------------------------------------------------------

  #isDisposed(): boolean {
    return this.#state === 'disposed';
  }

  // Verification supersedes outstanding loads, even when the revision string is reused.
  #resetCatalog(revision: string | undefined, adapter: string | undefined): void {
    this.#catalogEpoch++;
    this.#descriptorLoad = undefined;
    this.#catalogRevision = revision;
    this.#adapterInstanceId = adapter;
    this.#catalogCache.clear();
    this.#schemas.clear();
    if (
      !adapter ||
      !this.#descriptors ||
      revision !== this.#descriptors.revision ||
      adapter !== this.#descriptors.adapterInstanceId
    ) {
      this.#descriptors = undefined;
    }
  }

  /** A current-state answer from the connected gateway may announce another catalog revision. */
  #observeRevision(epoch: number, result: { gatewaySessionId: string; catalogRevision: string }): void {
    if (
      epoch === this.#catalogEpoch &&
      (!this.#connection || result.gatewaySessionId === this.#gatewaySessionId) &&
      result.catalogRevision !== this.#catalogRevision
    ) {
      if (this.#descriptors?.revision === result.catalogRevision) {
        this.#catalogRevision = result.catalogRevision;
      } else {
        this.#resetCatalog(result.catalogRevision, this.#adapterInstanceId);
      }
    }
  }

  async #descriptor<K extends 'signals' | 'entities' | 'reports'>(kind: K, id: string, options: DescriptorOptions) {
    const descriptor = validateDescriptor(
      kind,
      await this.#send(
        {
          method: 'GET',
          path: `${kind}/${encodeURIComponent(id)}`,
          query: { providerId: options.providerId },
          idempotent: true,
        },
        options,
      ),
    );
    if (descriptor.id !== id || (options.providerId !== undefined && descriptor.providerId !== options.providerId))
      throw new MoavProtocolError(kind, '$', 'unexpected descriptor');
    return descriptor;
  }

  #isCurrentCatalog(epoch: number, manifest: CatalogManifest): boolean {
    return (
      epoch === this.#catalogEpoch &&
      (this.#catalogRevision === undefined || manifest.revision === this.#catalogRevision) &&
      (this.#adapterInstanceId === undefined || manifest.adapterInstanceId === this.#adapterInstanceId)
    );
  }

  #useDescriptors(manifest: CatalogManifest): void {
    const signals = new Map<string, SignalDescriptor>();
    for (const descriptor of manifest.signals) {
      signals.set(descriptorKey(descriptor.providerId, descriptor.id), descriptor);
    }
    this.#descriptors = { revision: manifest.revision, adapterInstanceId: manifest.adapterInstanceId, signals };
  }

  /**
   * Loads the catalog once when no descriptors are cached. Only an incompatible catalog, an abort or disposal fails the
   * caller; any other failure leaves values validated structurally (and counted in `unverifiedObservations`).
   */
  async #ensureDescriptors(signal: AbortSignal | undefined): Promise<void> {
    if (this.#descriptors) {
      return;
    }
    this.#descriptorLoad ??= this.getCatalog().then(
      () => undefined,
      (error: unknown) => {
        if (error instanceof MoavCompatibilityError || error instanceof MoavDisposedError) {
          throw error;
        }
        this.#logger?.warn?.(`moav: catalog unavailable for value validation: ${describe(error)}`);
      },
    );
    const epoch = this.#catalogEpoch;
    const load = this.#descriptorLoad;
    try {
      await raceAbort(load, signal);
      if (epoch !== this.#catalogEpoch) return this.#ensureDescriptors(signal);
    } finally {
      if (this.#descriptorLoad === load) {
        // Settled loads are not reused: a later call retries when the catalog was unavailable.
        void load.then(
          () => this.#clearLoad(load),
          () => this.#clearLoad(load),
        );
      }
    }
  }

  #clearLoad(load: Promise<void>): void {
    if (this.#descriptorLoad === load) {
      this.#descriptorLoad = undefined;
    }
  }

  /** {@link ObservationInspector} over the cached descriptors (matched by provider, signal and catalog revision). */
  readonly #inspect = (observation: SignalObservation, context: string, path: string): boolean => {
    const catalog = this.#descriptors;
    const descriptor =
      catalog && catalog.revision === observation.catalogRevision
        ? catalog.signals.get(descriptorKey(observation.providerId, observation.signalId))
        : undefined;
    if (!descriptor) {
      this.#unverified++;
      return false;
    }
    checkObservationValue(observation, descriptor, context, path);
    return true;
  };

  /**
   * Current-state answer: every state is a requested stream, its `latest`/`lastValid` belong to that stream and to the
   * response's gateway session, and their values match the descriptors.
   */
  #checkCurrentSignals(result: CurrentSignalsResult, streams: readonly StreamKey[]): void {
    const context = 'POST current/signals/query';
    if (result.items.length !== streams.length)
      throw new MoavProtocolError(context, '$.items', 'expected one state per requested stream');
    const requested = new Map<string, number>();
    for (const stream of streams) {
      const key = streamIdentity(stream);
      requested.set(key, (requested.get(key) ?? 0) + 1);
    }
    result.items.forEach((state, i) => {
      const path = `$.items[${i}]`;
      const key = streamIdentity(state);
      const remaining = requested.get(key);
      if (!remaining) {
        throw new MoavProtocolError(context, path, 'must be one of the requested streams');
      }
      requested.set(key, remaining - 1);
      for (const field of ['latest', 'lastValid'] as const) {
        const observation = state[field];
        if (!observation) {
          continue;
        }
        if (streamIdentity(observation) !== key) {
          throw new MoavProtocolError(context, `${path}.${field}`, "must belong to its state's stream");
        }
        if (observation.gatewaySessionId !== result.gatewaySessionId) {
          // M1 restores no state from earlier runtimes: another session's observation is not current data.
          throw new MoavProtocolError(
            context,
            `${path}.${field}.gatewaySessionId`,
            "must be the response's gatewaySessionId",
          );
        }
        this.#inspect(observation, context, `${path}.${field}`);
      }
    });
  }

  #ensureNotDisposed(): void {
    if (this.#isDisposed()) {
      throw new MoavDisposedError();
    }
  }

  async #send(request: RestRequest, options: CallOptions): Promise<unknown> {
    return (await this.#sendRaw(request, options)).body;
  }

  async #sendRaw(request: RestRequest, options: CallOptions): Promise<RestResponse<unknown>> {
    this.#ensureNotDisposed();
    const linked = linkSignals(options.signal, this.#lifetime.signal);
    try {
      return await this.#rest.send<unknown>({ ...request, signal: linked.signal });
    } finally {
      linked.dispose();
    }
  }

  async #page<K extends 'signals' | 'entities' | 'reports'>(kind: K, options: PageOptions) {
    const { providerId, search, limit, cursor } = options;
    const query = { providerId, search, limit, cursor };
    return validatePage(kind, await this.#send({ method: 'GET', path: kind, query, idempotent: true }, options));
  }

  async *#iterate<T>(
    kind: 'signals' | 'entities' | 'reports',
    options: IterateOptions,
  ): AsyncGenerator<T, void, undefined> {
    let cursor: string | undefined;
    do {
      const page = (await this.#page(kind, {
        providerId: options.providerId,
        search: options.search,
        limit: options.pageSize,
        cursor,
        signal: options.signal,
      })) as Page<T>;
      for (const item of page.items) {
        this.#ensureNotDisposed();
        throwIfAborted(options.signal);
        yield item;
      }
      cursor = page.hasMore ? page.nextCursor : undefined;
    } while (cursor !== undefined);
  }

  #startAttempt(): ConnectAttempt {
    const attempt: ConnectAttempt = {
      controller: new AbortController(),
      connection: undefined,
      interrupted: false,
      promise: Promise.resolve(),
    };
    attempt.promise = this.#connect(attempt).finally(() => {
      if (this.#attempt === attempt) {
        this.#attempt = undefined;
      }
    });
    // Callers observe the outcome through connect(); never leave it unhandled when every caller stopped waiting.
    attempt.promise.catch(() => undefined);
    return attempt;
  }

  async #connect(attempt: ConnectAttempt): Promise<void> {
    const { signal } = attempt.controller;
    this.#setState('connecting');
    const deadline = this.#connectTimeoutMs === undefined ? undefined : Date.now() + this.#connectTimeoutMs;
    try {
      // Failure n waits retryDelay(n - 1): 0, 1, 2, 5, 10, 30, 30, ... s - the automatic-reconnect schedule.
      for (let failures = 0; ; failures++) {
        try {
          await this.#connectOnce(attempt, signal);
          return;
        } catch (error) {
          if (signal.aborted || isPermanent(error)) {
            throw error;
          }
          const wait = retryDelay(failures);
          if (deadline !== undefined && Date.now() + wait >= deadline) {
            throw error;
          }
          this.#logger?.debug?.(`moav: connect failed (${describe(error)}); retrying in ${wait} ms`);
          await delay(wait, signal);
        }
      }
    } catch (error) {
      if (this.#attempt === attempt && !this.#isDisposed()) {
        this.#setState('disconnected');
      }
      throw signal.aborted ? abortReason(signal) : error;
    }
  }

  /**
   * One connection try: compatibility check (single REST attempt; the caller's loop owns retries), transport start,
   * then a second `/system/info` read once the transport is up, so the gateway session the client checks envelopes
   * against belongs to the gateway the transport actually reached (a restart between the two would otherwise pin a
   * stale session). The connection is committed only if it is still connected at that point.
   */
  async #connectOnce(attempt: ConnectAttempt, signal: AbortSignal): Promise<void> {
    throwIfAborted(signal);
    await this.#fetchInfo(signal);
    const headers: Record<string, string> =
      this.applicationId === undefined ? {} : { [APPLICATION_ID_HEADER]: this.applicationId };
    const connection: HubConnectionLike = this.#factory({
      url: `${this.baseUrl}${HUB_PATH}`,
      headers,
      logger: this.#logger,
      onConnectionLimit: (error) => this.#onReconnectLimited(connection, error),
    });
    attempt.connection = connection;
    attempt.interrupted = false;
    attempt.refused = undefined;
    this.#wire(connection);
    let info: SystemInfo;
    try {
      try {
        await raceAbort(connection.start(), signal);
      } catch (error) {
        throwIfAborted(signal);
        throw (
          asConnectionLimit(error) ??
          new MoavConnectionError(`Could not start the real-time connection: ${describe(error)}`, { cause: error })
        );
      }
      throwIfAborted(signal);
      info = await this.#fetchInfo(signal);
      throwIfAborted(signal);
      if (attempt.refused) throw attempt.refused;
      if (connection.state !== 'Connected' || attempt.interrupted) {
        throw new MoavConnectionError('The real-time connection dropped while it was being verified.');
      }
    } catch (error) {
      // An unconfirmed stop is tracked in #unstopped and reported by disconnect()/dispose().
      await this.#stopTransport(connection).catch(() => undefined);
      throwIfAborted(signal);
      throw error;
    }
    this.#connection = connection;
    this.#gatewaySessionId = info.gatewaySessionId;
    this.#resetCatalog(info.catalogRevision, info.adapterInstanceId);
    this.#setState('connected');
  }

  /** Single-attempt `GET /system/info` plus the API-major check (`MoavCompatibilityError` is permanent). */
  async #fetchInfo(signal: AbortSignal): Promise<SystemInfo> {
    const response = await this.#sendRaw({ method: 'GET', path: 'system/info', idempotent: false }, { signal });
    const info = validateSystemInfo(response.body, 'GET system/info');
    if (!isCompatibleApiVersion(info.apiVersion)) {
      throw new MoavCompatibilityError(info.apiVersion, SUPPORTED_API_MAJOR);
    }
    return info;
  }

  #wire(connection: HubConnectionLike): void {
    for (const kind of [
      'SubscriptionAck',
      'Snapshot',
      'SnapshotComplete',
      'SignalBatch',
      'ReportBatch',
      'DeliveryGap',
    ] as const) {
      connection.on(kind, (payload: unknown) => {
        if (this.#connection !== connection) return;
        const id = envelopeSubscriptionId(payload);
        const target = id === undefined ? undefined : this.#routes.get(id);
        if (!target) {
          this.#logger?.debug?.('moav: dropping an event for unknown subscription ' + String(id));
          return;
        }
        if (!(target instanceof SubscriptionHandle)) {
          if (kind === 'SubscriptionAck') {
            try {
              const ack = validateSubscriptionAck(payload);
              if (ack.gatewaySessionId === this.#gatewaySessionId) this.#settleCancelled(connection, target, ack);
            } catch {
              // A malformed event cannot confirm ownership.
            }
          }
          return;
        }
        target.handleEvent(
          kind,
          id === target.subscriptionId ? payload : { ...(payload as object), subscriptionId: target.subscriptionId },
        );
        if (target.closedByGateway) this.#forget(target);
      });
    }
    connection.onreconnecting((error) => {
      if (this.#attempt?.connection === connection && this.#connection !== connection) {
        // Not committed yet: the attempt discards this transport and retries.
        this.#attempt.interrupted = true;
      }
      if (this.#connection !== connection || this.#isDisposed()) {
        return;
      }
      // Supersede a verification still running for an earlier reconnect.
      this.#cancelVerification();
      this.#setState('reconnecting');
      this.#reconnectWait ??= deferred();
      this.#routes.clear();
      this.#cache?.markStale();
      for (const watch of this.#watches) watch.interrupt();
      for (const watch of this.#health) watch.interrupt();
      for (const h of this.#subscriptions.values()) {
        if (h.established && !h.isTerminal) h.interrupt();
        else {
          h.claimRelease();
          h.terminate('interrupted', new MoavConnectionError('Connection interrupted', { cause: error }));
          this.#forget(h);
        }
      }
    });
    connection.onreconnected(() => {
      if (this.#connection !== connection || this.#isDisposed()) {
        return;
      }
      // Stay 'reconnecting' until /system/info confirms compatibility and refreshes the gateway session: until then no
      // subscription can be made (or acknowledged) against the previous session.
      this.#cancelVerification();
      this.#setState('reconnecting');
      this.#reconnectWait ??= deferred();
      const verification = new AbortController();
      this.#verification = verification;
      void this.#verifyAfterReconnect(connection, verification.signal).catch((cause: unknown) => {
        if (this.#verification !== verification) return;
        this.#dropConnection(connection, new MoavConnectionError('Reconnect verification failed.', { cause }));
        return this.#stopTransport(connection).catch(() => undefined);
      });
    });
    connection.onclose((error) => {
      const limit = asConnectionLimit(error);
      if (limit && this.#attempt?.connection === connection) this.#attempt.refused = limit;
      this.#dropConnection(
        connection,
        limit ??
          new MoavConnectionError(`The real-time connection closed${error ? `: ${error.message}` : '.'}`, {
            cause: error,
          }),
      );
    });
  }

  /**
   * A reconnect attempt was refused for the connection limit. Reconnecting continues with backoff; whoever waits for
   * this reconnect gets the typed error now, and later callers wait for the next outcome.
   */
  #onReconnectLimited(connection: HubConnectionLike, error: MoavConnectionLimitError): void {
    if (this.#connection !== connection || this.#isDisposed()) return;
    const wait = this.#reconnectWait;
    this.#reconnectWait = undefined;
    wait?.reject(error);
  }

  /** Forgets a connection that closed (or was stopped) and ends its handles as interrupted. */
  #dropConnection(connection: HubConnectionLike, error: Error): void {
    if (this.#connection !== connection) {
      return;
    }
    this.#detach('interrupted', error);
  }

  /** Detaches the current connection: no routing, no verification, waiters rejected, every handle ended. */
  #detach(state: 'closed' | 'interrupted', error: Error, waitError: Error = error): void {
    for (const watch of this.#watches) watch.detach();
    for (const watch of this.#health) watch.detach(state === 'closed' ? undefined : error);
    this.#connection = undefined;
    this.#cancelVerification();
    if (!this.#isDisposed()) {
      this.#setState('disconnected');
    }
    const wait = this.#reconnectWait;
    this.#reconnectWait = undefined;
    wait?.reject(waitError);
    this.#closeAll(state, error);
  }

  #cancelVerification(): void {
    this.#verification?.abort();
    this.#verification = undefined;
  }

  /**
   * After an automatic reconnect: re-read `/system/info` (retrying transient failures on the reconnect schedule) and
   * only then return to `connected` with the refreshed gateway session. An incompatible API major (or another permanent
   * answer) stops the connection. A response for a superseded reconnect (the connection dropped or reconnected again,
   * or the client was stopped) is ignored.
   */
  async #verifyAfterReconnect(connection: HubConnectionLike, signal: AbortSignal): Promise<void> {
    const current = (): boolean => !signal.aborted && this.#connection === connection && !this.#isDisposed();
    for (let failures = 0; ; failures++) {
      let info: SystemInfo;
      try {
        info = await this.#fetchInfo(signal);
      } catch (error) {
        if (!current()) {
          return;
        }
        if (isPermanent(error)) {
          const reason =
            error instanceof MoavError
              ? error
              : new MoavConnectionError(`Verification after reconnect failed: ${describe(error)}`, { cause: error });
          this.#logger?.error?.(`moav: ${reason.message} Stopping the real-time connection.`);
          this.#dropConnection(connection, reason);
          await this.#stopTransport(connection).catch(() => undefined);
          return;
        }
        const wait = retryDelay(failures);
        this.#logger?.warn?.(`moav: verification after reconnect failed (${describe(error)}); retrying in ${wait} ms`);
        try {
          await delay(wait, signal);
        } catch {
          return;
        }
        if (!current()) {
          return;
        }
        continue;
      }
      if (!current()) {
        return;
      }
      this.#verification = undefined;
      this.#gatewaySessionId = info.gatewaySessionId;
      this.#resetCatalog(info.catalogRevision, info.adapterInstanceId);
      this.#setState('connected');
      for (const watch of this.#watches) watch.restore(randomId(), info.gatewaySessionId);
      for (const watch of this.#health) watch.restore(randomId(), info.gatewaySessionId);
      const handles = [...this.#subscriptions.values()].filter((h) => h.state === 'interrupted');
      if (handles.length) {
        const refresh = this.#descriptors ? undefined : this.getCatalog({ signal });
        if (refresh) {
          // Concurrent new subscriptions share the refreshed descriptors.
          const load = refresh.then(
            () => undefined,
            () => undefined,
          );
          this.#descriptorLoad = load;
          void load.then(() => this.#clearLoad(load));
        }
        for (const handle of handles) void this.#restore(connection, handle, info, refresh);
      }
      const wait = this.#reconnectWait;
      this.#reconnectWait = undefined;
      wait?.resolve();
      return;
    }
  }

  async #update(connection: HubConnectionLike, h: SubscriptionHandle, o: Selection) {
    throwIfAborted(o.signal);
    if (!o.streams.length) throw new TypeError('Expected streams');
    if (h.replacing || h.state !== 'live' || this.#routes.get(h.wireId) !== h)
      throw new MoavConnectionError('Subscription is not ready for replacement');
    const generation = h.controller.signal;
    const prior = h.ack;
    const next = copySelection({ ...o, recovery: h.selection.recovery });
    h.guard?.check(next.streams);
    h.replacing = next;
    const work = async () => {
      try {
        const result = await connection.invoke<unknown>(
          h.reports ? 'UpdateReportSubscription' : 'UpdateSignalSubscription',
          requestFor(next, h.wireId, o.includeSnapshot ?? true),
        );
        throwIfAborted(generation);
        const ack = validateSubscriptionAck(result, h.reports);
        if (!ack.accepted && h.ack === prior) throw rejectionError(h.subscriptionId, ack.rejections);
        checkConfirmation(ack, h.wireId, this.#gatewaySessionId, h);
        if (h.ack === prior) throw new MoavProtocolError('update', '$', 'missing acknowledgement event');
        return h.ack;
      } catch (e) {
        if (generation.aborted) throw e;
        if (e instanceof MoavProtocolError || h.ack !== prior) h.fault(e instanceof Error ? e : new Error(String(e)));
        throw e instanceof MoavError ? e : this.#mapInvokeError(e, h.subscriptionId, connection);
      } finally {
        if (h.replacing === next) h.rejectReplacement();
      }
    };
    return raceAbort(raceAbort(work(), generation), o.signal);
  }
  async #restore(
    connection: HubConnectionLike,
    h: SubscriptionHandle,
    info: SystemInfo,
    refresh: Promise<CatalogManifest> | undefined,
  ) {
    const policy = h.selection.recovery ?? 'snapshot';
    let backfilling = typeof policy === 'object';
    // A backfilling handle that asked for a snapshot gets authoritative current state again (api.md "Recovery").
    let snapshot = policy === 'snapshot' || (backfilling && (h.selection.includeSnapshot ?? true));
    h.resume(randomId(), info.gatewaySessionId, snapshot, backfilling);
    const signal = h.controller.signal;
    h.recoveryError = undefined;
    try {
      if (refresh) {
        const catalog = await raceAbort(refresh, signal);
        throwIfAborted(signal);
        if (catalog.revision !== info.catalogRevision || catalog.adapterInstanceId !== info.adapterInstanceId)
          throw new MoavProtocolError('catalog', '$', 'unexpected catalog revision');
        const removed = h.selection.streams.filter((k) =>
          'signalId' in k
            ? !catalog.signals.some((s) => s.providerId === k.providerId && s.id === k.signalId)
            : !catalog.reports.some((s) => s.providerId === k.providerId && s.id === k.reportId),
        );
        if (removed.length)
          throw rejectionError(
            h.subscriptionId,
            removed.map((stream) => ({ stream, code: 'STREAM_REMOVED', detail: 'Stream removed from catalog' })),
          );
      }
      if (h.guard) {
        const catalog = await raceAbort(this.getCatalog({ signal }), signal);
        throwIfAborted(signal);
        h.guard.verify(catalog, h.selection.streams);
      }
      for (;;) {
        throwIfAborted(signal);
        const wire = h.wireId;
        this.#routes.set(wire, h);
        const invocation = connection.invoke<unknown>(
          h.reports ? 'SubscribeReports' : 'SubscribeSignals',
          requestFor(h.selection, wire, snapshot),
        );
        let result: unknown;
        try {
          result = await raceAbort(invocation, signal);
        } catch (e) {
          if (signal.aborted && h.isTerminal && !h.isAcknowledged && this.#connection === connection) {
            const route = { wireId: wire, subscriptionId: h.subscriptionId };
            this.#routes.set(wire, route);
            this.#watchCancelled(connection, route, invocation);
          }
          throw e;
        }
        throwIfAborted(signal);
        const ack = validateSubscriptionAck(result, h.reports);
        checkConfirmation(ack, wire, info.gatewaySessionId, h);
        if (!ack.accepted) throw rejectionError(h.subscriptionId, ack.rejections);
        if (!h.isAcknowledged) throw new MoavProtocolError('reconnect', '$', 'missing acknowledgement event');
        if (typeof policy === 'object' && backfilling) {
          try {
            if (snapshot) await raceAbort(h.snapshot, signal);
            await backfill(this.history, h, policy.durationMs, signal);
          } catch (e) {
            throwIfAborted(signal);
            h.recoveryError = e instanceof Error ? e : new Error(String(e));
            const removed = await connection.invoke<unknown>('Unsubscribe', wire);
            throwIfAborted(signal);
            if (typeof removed !== 'boolean')
              throw new MoavProtocolError('Unsubscribe', '$', 'unconfirmed recovery release');
            this.#routes.delete(wire);
            backfilling = false;
            snapshot = true;
            h.resetForSnapshot(randomId());
            continue;
          }
        }
        throwIfAborted(signal);
        h.finishRecovery();
        return;
      }
    } catch (e) {
      if (signal.aborted) return;
      const error = e instanceof MoavError ? e : this.#mapInvokeError(e, h.subscriptionId, connection);
      h.recoveryError = error;
      if (!h.isAcknowledged && this.#routes.get(h.wireId) === h && e instanceof MoavProtocolError)
        void this.#releaseOnServer(connection, h).catch(() => undefined);
      h.fault(error);
    }
  }
  async #disconnect(): Promise<void> {
    const reason = this.#isDisposed()
      ? new MoavDisposedError()
      : new MoavConnectionError('disconnect() was called while connecting.');
    const attempt = this.#attempt;
    this.#attempt = undefined;
    attempt?.controller.abort(reason);
    const connection = this.#connection;
    this.#detach('closed', new MoavConnectionError('The client disconnected.'), reason);
    // Stop the current and starting transports plus any stop still in flight (e.g. from a concurrent disconnect()),
    // and retry transports whose earlier stop failed while connected.
    const first = new Set<HubConnectionLike>([...this.#stopping.keys(), ...this.#unstopped]);
    if (connection) {
      first.add(connection);
    }
    if (attempt?.connection) {
      first.add(attempt.connection);
    }
    const [stops] = await Promise.all([
      Promise.allSettled([...first].map((c) => this.#stopTransport(c))),
      // Teardown completes only once the outstanding attempt has settled.
      attempt?.promise.catch(() => undefined),
    ]);
    // Stops begun meanwhile (by the settling attempt or a failed Unsubscribe) are awaited too.
    const later = [...this.#stopping.keys(), ...this.#unstopped].filter((c) => !first.has(c));
    const all = [...stops, ...(await Promise.allSettled(later.map((c) => this.#stopTransport(c))))];
    const failed = all.find((r): r is PromiseRejectedResult => r.status === 'rejected');
    if (failed) {
      throw failed.reason;
    }
  }

  /**
   * Stops a transport once; concurrent callers share the same promise. Resolves when the transport stopped (or is no
   * longer connected). If stop() fails while the transport still reports itself connected, the connection is
   * remembered for the next disconnect()/dispose() and the promise rejects with `MoavConnectionError`.
   */
  #stopTransport(connection: HubConnectionLike): Promise<void> {
    const inFlight = this.#stopping.get(connection);
    if (inFlight) {
      return inFlight;
    }
    const stopping = (async (): Promise<void> => {
      try {
        await connection.stop();
        this.#unstopped.delete(connection);
      } catch (error) {
        if (connection.state === 'Connected' || connection.state === 'Reconnecting') {
          this.#unstopped.add(connection);
          throw new MoavConnectionError(`The real-time connection could not be stopped: ${describe(error)}`, {
            cause: error,
          });
        }
        this.#unstopped.delete(connection);
        this.#logger?.warn?.(`moav: stopping the real-time connection failed: ${describe(error)}`);
      }
    })();
    this.#stopping.set(connection, stopping);
    const settle = (): void => {
      if (this.#stopping.get(connection) === stopping) {
        this.#stopping.delete(connection);
      }
    };
    stopping.then(settle, settle);
    return stopping;
  }

  /**
   * Ends every routed handle. The gateway drops connection-scoped subscriptions with the connection, so the release is
   * claimed here. A deliberate close (`closed`) completes acknowledged handles normally; pending handles get `error` so
   * their subscribe call rejects.
   */
  #closeAll(state: 'closed' | 'interrupted', error: Error): void {
    const handles = [...this.#subscriptions.values()];
    this.#subscriptions.clear();
    this.#routes.clear();
    for (const handle of handles) {
      this.#cache?.detach(handle);
      handle.claimRelease();
      handle.terminate(state, state === 'closed' && handle.isAcknowledged ? undefined : error);
    }
  }

  #forget(handle: Route): void {
    if (this.#subscriptions.get(handle.subscriptionId) === handle) {
      this.#subscriptions.delete(handle.subscriptionId);
    }
    if (this.#routes.get(handle.wireId) === handle) this.#routes.delete(handle.wireId);
  }

  /**
   * Ends a cancelled subscribe call and returns the abort reason. An acceptance (already signalled by the
   * `SubscriptionAck` event, or carried by the eventual invocation result) is released exactly once.
   */
  #cancelSubscribe(
    connection: HubConnectionLike,
    handle: SubscriptionHandle,
    invocation: Promise<unknown>,
    signal: AbortSignal,
  ): unknown {
    const reason = abortReason(signal);
    if (handle.isAcknowledged) {
      this.#abandon(connection, handle, undefined);
    } else {
      handle.terminate('closed');
      if (this.#routes.get(handle.wireId) === handle) {
        // Keep only the IDs. A late acceptance must never release a replacement with the same public ID.
        this.#forget(handle);
        const route = { wireId: handle.wireId, subscriptionId: handle.subscriptionId };
        this.#routes.set(route.wireId, route);
        this.#watchCancelled(connection, route, invocation);
      }
    }
    return reason;
  }

  #watchCancelled(connection: HubConnectionLike, route: CancelledRoute, invocation: Promise<unknown>): void {
    invocation.then(
      (result) => this.#settleCancelled(connection, route, result),
      () => this.#settleCancelled(connection, route, undefined),
    );
  }

  #settleCancelled(connection: HubConnectionLike, route: CancelledRoute, result: unknown): void {
    if (this.#routes.get(route.wireId) !== route || this.#releasing.has(route)) return;
    if (isAccepted(result)) void this.#releaseOnServer(connection, route).catch(() => undefined);
    else this.#forget(route);
  }

  /**
   * Gives up a handle after a failed subscribe call. When the gateway accepted it (the invocation result says so, or an
   * accepted `SubscriptionAck` event arrived) the release is claimed and sent exactly once; routing ends when the
   * gateway confirms. Otherwise routing ends now.
   */
  #abandon(connection: HubConnectionLike, handle: SubscriptionHandle, result: unknown, error?: Error): void {
    handle.terminate(error instanceof MoavProtocolError ? 'faulted' : 'closed', error);
    if ((isAccepted(result) || handle.isAcknowledged) && handle.claimRelease()) {
      this.#releaseOnServer(connection, handle).catch(() => undefined);
    } else if (!this.#releasing.has(handle)) {
      this.#forget(handle);
    }
  }

  /**
   * Releases a gateway registration and keeps routing it until the gateway confirms (`Unsubscribe` returned a boolean)
   * or the owning connection is gone (the gateway drops connection-scoped subscriptions with it). If the invocation
   * fails on a healthy connection, removal cannot be confirmed: the connection is stopped so the gateway releases
   * everything it holds for it, and the failure is reported as `MoavConnectionError`.
   */
  async #releaseOnServer(connection: HubConnectionLike, handle: Route): Promise<void> {
    // Reconnect reuses the hub object but invalidates every wire route.
    const ownsRoute = () =>
      this.#routes.get(handle.wireId) === handle && this.#connection === connection && connection.state === 'Connected';
    this.#releasing.add(handle);
    try {
      if (!ownsRoute()) {
        return;
      }
      let confirmed: unknown;
      let failure: unknown;
      try {
        confirmed = await connection.invoke<unknown>('Unsubscribe', handle.wireId);
      } catch (error) {
        failure = error;
      }
      if (typeof confirmed === 'boolean') {
        return;
      }
      if (!ownsRoute()) {
        return;
      }
      const cause = failure ?? new MoavProtocolError('Unsubscribe result', '$', 'must be a boolean');
      this.#logger?.warn?.(
        `moav: ${subscriptionContext(handle)} Unsubscribe was not confirmed (${describe(cause)}); stopping the connection.`,
      );
      const error = new MoavConnectionError(
        `Unsubscribe of '${handle.subscriptionId}' could not be confirmed (${describe(cause)}); the real-time ` +
          'connection was stopped so the gateway releases its subscriptions.',
        { cause },
      );
      this.#dropConnection(connection, error);
      // An unconfirmed stop is tracked in #unstopped and reported by disconnect()/dispose().
      await this.#stopTransport(connection).catch(() => undefined);
      throw error;
    } finally {
      this.#releasing.delete(handle);
      this.#forget(handle);
    }
  }

  #mapInvokeError(error: unknown, subscriptionId: string, connection: HubConnectionLike): Error {
    if (error instanceof MoavProtocolError) {
      return error;
    }
    const parsed = parseHubError(error);
    if (parsed) {
      return new MoavSubscriptionError(parsed.code, parsed.detail, subscriptionId, [], { cause: error });
    }
    if (this.#connection !== connection || connection.state !== 'Connected') {
      return new MoavConnectionError(`SubscribeSignals failed: ${describe(error)}`, { cause: error });
    }
    return new MoavSubscriptionError(
      'SUBSCRIPTION_FAILED',
      `SubscribeSignals failed: ${describe(error)}`,
      subscriptionId,
      [],
      { cause: error },
    );
  }
}

/**
 * Extracts `CODE: detail` from a hub error message. The gateway raises `HubException("CODE: detail")`; SignalR may wrap
 * it (e.g. "An unexpected error occurred invoking 'X' on the server. HubException: CODE: detail").
 */
export function parseHubError(error: unknown): { code: string; detail: string } | undefined {
  const message = error instanceof Error ? error.message : typeof error === 'string' ? error : '';
  const match = /(?:^|[\s:.])([A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+):\s*([\s\S]*)$/.exec(message);
  if (!match?.[1]) {
    return undefined;
  }
  return { code: match[1], detail: (match[2] ?? '').trim() || match[1] };
}

/** Checks that a confirmation answers this request and agrees with an accepted `SubscriptionAck` event, if any. */
function checkConfirmation(
  ack: SubscriptionAck,
  subscriptionId: string,
  gatewaySessionId: string | undefined,
  handle: SubscriptionHandle,
): void {
  if (ack.subscriptionId !== subscriptionId) {
    throw new MoavProtocolError(
      'SubscribeSignals result',
      '$.subscriptionId',
      `must be the requested '${subscriptionId}'`,
    );
  }
  if (gatewaySessionId !== undefined && ack.gatewaySessionId !== gatewaySessionId) {
    throw new MoavProtocolError(
      'SubscribeSignals result',
      '$.gatewaySessionId',
      'must be the connected gateway session',
    );
  }
  if (handle.isAcknowledged && !sameAcknowledgement(handle.ack, { ...ack, subscriptionId: handle.subscriptionId })) {
    throw new MoavProtocolError(
      'SubscribeSignals result',
      '$',
      'must match the SubscriptionAck event (accepted, gatewaySessionId, generation, revision, effective policy)',
    );
  }
}

/** Errors after which retrying `connect()` cannot help. */
function isPermanent(error: unknown): boolean {
  if (error instanceof MoavConnectionError && !(error instanceof MoavConnectionLimitError)) {
    return false;
  }
  if (error instanceof MoavApiError) {
    return error.status < 500 && error.status !== 408 && error.status !== 429;
  }
  return true;
}

function descriptorKey(providerId: string, signalId: string): string {
  return `${providerId}\u0000${signalId}`;
}

function isAccepted(result: unknown): boolean {
  return typeof result === 'object' && result !== null && (result as { accepted?: unknown }).accepted === true;
}

interface Deferred {
  readonly promise: Promise<void>;
  resolve(): void;
  reject(error: unknown): void;
}

function deferred(): Deferred {
  let resolve!: () => void;
  let reject!: (error: unknown) => void;
  const promise = new Promise<void>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  // Observed so a rejection nobody waits for is not reported as unhandled.
  promise.catch(() => undefined);
  return { promise, resolve, reject };
}

function rejectionError(subscriptionId: string, rejections: readonly StreamRejection[]): MoavSubscriptionError {
  const first = rejections[0];
  const code = first && rejections.every((r) => r.code === first.code) ? first.code : 'VALIDATION_FAILED';
  const reasons = rejections
    .map((r) => `${'signalId' in r.stream ? streamKeyToString(r.stream) : r.stream.reportId}: ${r.code}`)
    .join('; ');
  return new MoavSubscriptionError(
    code,
    `Subscription '${subscriptionId}' was rejected${reasons ? ` (${reasons})` : ''}.`,
    subscriptionId,
    rejections,
  );
}

/** Current reports: one state per requested stream, each latest belonging to it and to the response's session. */
function checkCurrentReports(result: CurrentReportsResult, streams: readonly ReportKey[]): void {
  const context = 'POST current/reports/query';
  const keyOf = (k: { providerId: string; entityId?: string | null; reportId: string }) =>
    JSON.stringify([k.providerId, k.entityId ?? null, k.reportId]);
  const requested = streams.map(keyOf).sort();
  const answered = result.items.map(keyOf).sort();
  if (requested.length !== answered.length || requested.some((key, i) => key !== answered[i]))
    throw new MoavProtocolError(context, '$.items', 'expected one state per requested stream');
  result.items.forEach((state, i) => {
    const latest = state.latest;
    if (!latest) return;
    if (identity(latest) !== identity(state))
      throw new MoavProtocolError(context, `$.items[${i}].latest`, "must belong to its state's stream");
    if (latest.gatewaySessionId !== result.gatewaySessionId)
      throw new MoavProtocolError(
        context,
        `$.items[${i}].latest.gatewaySessionId`,
        "must be the response's gatewaySessionId",
      );
  });
}

function wireReportKey(key: ReportKey): ReportKey {
  const entityId: string | null | undefined = key.entityId;
  return entityId === undefined || entityId === null
    ? { providerId: key.providerId, reportId: key.reportId }
    : { providerId: key.providerId, entityId, reportId: key.reportId };
}

/** Wire form of a stream key: omits an undefined/null entity. */
function wireKey(key: StreamKey): StreamKey {
  const entityId: string | null | undefined = key.entityId;
  return entityId === undefined || entityId === null
    ? { providerId: key.providerId, signalId: key.signalId }
    : { providerId: key.providerId, entityId, signalId: key.signalId };
}

function definedOnly(retry: RetryOptions | undefined): RetryOptions {
  if (!retry) {
    return {};
  }
  return Object.fromEntries(Object.entries(retry).filter(([, value]) => value !== undefined)) as RetryOptions;
}

function describe(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function randomId(): string {
  const cryptoApi = globalThis.crypto;
  if (typeof cryptoApi.randomUUID === 'function') {
    return cryptoApi.randomUUID();
  }
  // Non-secure browser contexts lack randomUUID: build an RFC 4122 v4 UUID from getRandomValues.
  const bytes = cryptoApi.getRandomValues(new Uint8Array(16));
  bytes[6] = ((bytes[6] ?? 0) & 0x0f) | 0x40;
  bytes[8] = ((bytes[8] ?? 0) & 0x3f) | 0x80;
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

function copySelection(o: Selection): Selection {
  return {
    ...o,
    streams: o.streams.map((key) =>
      'signalId' in key
        ? wireKey(key)
        : { providerId: key.providerId, reportId: key.reportId, ...(key.entityId ? { entityId: key.entityId } : {}) },
    ),
  } as Selection;
}
function requestFor(o: Selection, subscriptionId: string, includeSnapshot: boolean) {
  const { streams, delivery, intervalMs, qualityPolicy } = o;
  return {
    streams,
    subscriptionId,
    includeSnapshot,
    ...(delivery !== undefined ? { delivery } : {}),
    ...(intervalMs !== undefined ? { intervalMs } : {}),
    ...(qualityPolicy !== undefined ? { qualityPolicy } : {}),
  };
}
