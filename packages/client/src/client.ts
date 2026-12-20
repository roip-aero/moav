import { abortReason, isAbortError, linkSignals, raceAbort, throwIfAborted } from './abort.js';
import {
  MoavApiError,
  MoavCompatibilityError,
  MoavConnectionError,
  MoavDisposedError,
  MoavSubscriptionError,
} from './errors.js';
import { createSignalRConnection, HUB_PATH } from './hub.js';
import type { HubConnectionFactory, HubConnectionLike } from './hub.js';
import { APPLICATION_ID_HEADER, RestTransport } from './http.js';
import type { FetchLike, RestRequest, RestResponse, RetryOptions } from './http.js';
import type { MoavLogger } from './logger.js';
import { isCompatibleApiVersion, streamKeyToString, SUPPORTED_API_MAJOR } from './presence.js';
import { DEFAULT_BUFFER_CAPACITY, SubscriptionHandle } from './subscription.js';
import type { OverflowPolicy, SignalSubscription } from './subscription.js';
import type {
  CatalogManifest,
  CurrentSignalsResult,
  DeliveryGap,
  DeliveryMode,
  EntityDescriptor,
  Page,
  QualityPolicy,
  ReportDescriptor,
  SignalBatch,
  SignalDescriptor,
  SnapshotChunk,
  SnapshotComplete,
  StreamKey,
  StreamRejection,
  SubscribeSignalsRequest,
  SubscriptionAck,
  SystemInfo,
} from './types.js';

export interface CommunicationClientOptions {
  /** Gateway base URL, e.g. `http://127.0.0.1:5080`. `/api/v1/...` and `/hubs/v1/communication` are appended. */
  readonly baseUrl: string;
  /** Optional, authority-free caller identity sent as `X-Moav-Application-Id`. */
  readonly applicationId?: string | undefined;
  /** Timeout of one REST attempt in ms. Default 30 000. */
  readonly requestTimeoutMs?: number | undefined;
  /** Retry policy for safe REST calls (GET and the current-state query). Default: 3 attempts. */
  readonly retry?: RetryOptions | undefined;
  /** `fetch` implementation. Defaults to the global `fetch`. */
  readonly fetch?: FetchLike | undefined;
  /** Optional logger; the SDK is silent without one. */
  readonly logger?: MoavLogger | undefined;
  /** Real-time connection factory. Defaults to `@microsoft/signalr` with automatic reconnect. */
  readonly hubConnectionFactory?: HubConnectionFactory | undefined;
  /** Default per-subscription buffer capacity in batches. Default 1024. */
  readonly subscriptionBufferCapacity?: number | undefined;
}

/** Common options of every async method. */
export interface CallOptions {
  readonly signal?: AbortSignal | undefined;
}

export interface CatalogOptions extends CallOptions {
  /** `manifest` (default) omits schemas; `full` includes them. Each view is cached by its own ETag. */
  readonly view?: 'manifest' | 'full' | undefined;
}

export interface PageOptions extends CallOptions {
  readonly providerId?: string | undefined;
  /** Page size, 1..500 (gateway default 100). */
  readonly limit?: number | undefined;
  /** Opaque cursor from a previous page. */
  readonly cursor?: string | undefined;
}

export interface IterateOptions extends CallOptions {
  readonly providerId?: string | undefined;
  /** Page size used while following cursors. */
  readonly pageSize?: number | undefined;
}

export interface SubscribeSignalsOptions {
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
   * Aborting before the acknowledgement cancels the subscribe call (any late acceptance is released). Aborting after it
   * unsubscribes the handle, so the signal bounds the subscription's lifetime.
   */
  readonly signal?: AbortSignal | undefined;
}

/** `disconnected` → `connecting` → `connected` (⇄ `reconnecting`) → `disconnected`; `disposed` is final. */
export type ConnectionState = 'disconnected' | 'connecting' | 'connected' | 'reconnecting' | 'disposed';

const DEFAULT_TIMEOUT_MS = 30_000;
const DEFAULT_RETRY: Required<RetryOptions> = { maxAttempts: 3, baseDelayMs: 250, maxDelayMs: 10_000 };

/**
 * Moav gateway client: REST discovery and current state, plus explicit real-time subscriptions. No global state;
 * create one per gateway and dispose it when done.
 */
export class CommunicationClient {
  readonly baseUrl: string;
  readonly applicationId: string | undefined;

  readonly #rest: RestTransport;
  readonly #logger: MoavLogger | undefined;
  readonly #factory: HubConnectionFactory;
  readonly #bufferCapacity: number;
  readonly #lifetime = new AbortController();
  readonly #catalogCache = new Map<string, { etag: string; manifest: CatalogManifest }>();
  readonly #subscriptions = new Map<string, SubscriptionHandle>();
  #state: ConnectionState = 'disconnected';
  #connection: HubConnectionLike | undefined;
  #connecting: Promise<void> | undefined;
  #epoch = 0;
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
    this.#logger = options.logger;
    this.#factory = options.hubConnectionFactory ?? createSignalRConnection;
    this.#bufferCapacity = options.subscriptionBufferCapacity ?? DEFAULT_BUFFER_CAPACITY;
    this.#rest = new RestTransport({
      baseUrl: this.baseUrl,
      fetch: fetchImpl,
      requestTimeoutMs: timeout,
      applicationId: options.applicationId,
      retry: { ...DEFAULT_RETRY, ...definedOnly(options.retry) },
      random: Math.random,
      logger: options.logger,
    });
  }

  /** Real-time connection state. REST works in every state except `disposed`. */
  get connectionState(): ConnectionState {
    return this.#state;
  }

  /** Number of subscription handles routed on the current connection (pending or live). */
  get activeSubscriptionCount(): number {
    return this.#subscriptions.size;
  }

  // ---- REST ---------------------------------------------------------------------------------------------------------

  /** `GET /api/v1/system/info`. */
  async getSystemInfo(options: CallOptions = {}): Promise<SystemInfo> {
    return required(await this.#send<SystemInfo>({ method: 'GET', path: 'system/info', idempotent: true }, options));
  }

  /** `GET /api/v1/catalog`, revalidated with `If-None-Match`; a 304 returns the cached manifest. */
  async getCatalog(options: CatalogOptions = {}): Promise<CatalogManifest> {
    const view = options.view ?? 'manifest';
    const cached = this.#catalogCache.get(view);
    const request: RestRequest = {
      method: 'GET',
      path: 'catalog',
      idempotent: true,
      ...(view === 'full' ? { query: { view: 'full' } } : {}),
      ...(cached ? { headers: { 'If-None-Match': cached.etag } } : {}),
    };
    const response = await this.#sendRaw<CatalogManifest>(request, options);
    if (response.status === 304) {
      if (!cached) {
        throw new MoavApiError(304, undefined, 'The gateway answered 304 Not Modified without a cached catalog.');
      }
      return cached.manifest;
    }
    const manifest = required(response.body);
    const etag = response.headers.get('ETag');
    if (etag) {
      this.#catalogCache.set(view, { etag, manifest });
    } else {
      this.#catalogCache.delete(view);
    }
    return manifest;
  }

  /** One page of `GET /api/v1/signals`. */
  getSignals(options: PageOptions = {}): Promise<Page<SignalDescriptor>> {
    return this.#page<SignalDescriptor>('signals', options);
  }

  /** All signal descriptors, following cursors. */
  signals(options: IterateOptions = {}): AsyncGenerator<SignalDescriptor, void, undefined> {
    return this.#iterate<SignalDescriptor>('signals', options);
  }

  /** One page of `GET /api/v1/entities`. */
  getEntities(options: PageOptions = {}): Promise<Page<EntityDescriptor>> {
    return this.#page<EntityDescriptor>('entities', options);
  }

  /** All entity descriptors, following cursors. */
  entities(options: IterateOptions = {}): AsyncGenerator<EntityDescriptor, void, undefined> {
    return this.#iterate<EntityDescriptor>('entities', options);
  }

  /** One page of `GET /api/v1/reports`. */
  getReports(options: PageOptions = {}): Promise<Page<ReportDescriptor>> {
    return this.#page<ReportDescriptor>('reports', options);
  }

  /** All report descriptors, following cursors. */
  reports(options: IterateOptions = {}): AsyncGenerator<ReportDescriptor, void, undefined> {
    return this.#iterate<ReportDescriptor>('reports', options);
  }

  /**
   * `POST /api/v1/current/signals/query`: authoritative current state of explicit streams. Invalid streams fail the
   * whole query with a `MoavApiError` whose `rejections` lists every invalid stream. Safe to retry.
   */
  async queryCurrentSignals(streams: readonly StreamKey[], options: CallOptions = {}): Promise<CurrentSignalsResult> {
    return required(
      await this.#send<CurrentSignalsResult>(
        { method: 'POST', path: 'current/signals/query', body: { streams: streams.map(wireKey) }, idempotent: true },
        options,
      ),
    );
  }

  // ---- Real-time ----------------------------------------------------------------------------------------------------

  /**
   * Starts the real-time connection after checking API compatibility (`MoavCompatibilityError` when the major differs).
   * Concurrent calls share one attempt; calling it while connected (or reconnecting) is a no-op. Aborting `signal` only
   * stops this caller from waiting; the shared attempt continues and can be stopped with `disconnect()`.
   */
  connect(options: CallOptions = {}): Promise<void> {
    try {
      this.#ensureNotDisposed();
      throwIfAborted(options.signal);
    } catch (error) {
      return Promise.reject(error);
    }
    if (this.#connection) {
      return Promise.resolve();
    }
    if (!this.#connecting) {
      const attempt = this.#connect();
      this.#connecting = attempt;
      const clear = (): void => {
        if (this.#connecting === attempt) {
          this.#connecting = undefined;
        }
      };
      attempt.then(clear, clear);
    }
    return raceAbort(this.#connecting, options.signal);
  }

  /**
   * Subscribes to explicit signal streams. Resolves with a live handle once the gateway acknowledges; rejects with
   * `MoavSubscriptionError` (code plus per-stream `rejections`) when the request is rejected, or `MoavConnectionError`
   * when not connected. Requires `connect()` first.
   */
  async subscribeSignals(options: SubscribeSignalsOptions): Promise<SignalSubscription> {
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
    const subscriptionId = options.subscriptionId ?? randomId();
    if (this.#subscriptions.has(subscriptionId)) {
      throw new MoavSubscriptionError(
        'DUPLICATE_SUBSCRIPTION',
        `Subscription '${subscriptionId}' already exists on this client.`,
        subscriptionId,
      );
    }
    const includeSnapshot = options.includeSnapshot ?? true;
    const handle = new SubscriptionHandle({
      subscriptionId,
      includeSnapshot,
      bufferCapacity: options.bufferCapacity ?? this.#bufferCapacity,
      overflowPolicy: options.overflowPolicy ?? 'dropOldest',
      release: (h) => this.#release(connection, h),
      logger: this.#logger,
    });
    // Route events by the client-generated ID before invoking: the SubscriptionAck event, snapshot events and live
    // batches can all arrive before the invocation result.
    this.#subscriptions.set(subscriptionId, handle);

    const request: SubscribeSignalsRequest = {
      subscriptionId,
      streams: options.streams.map(wireKey),
      includeSnapshot,
      ...(options.delivery !== undefined ? { delivery: options.delivery } : {}),
      ...(options.intervalMs !== undefined ? { intervalMs: options.intervalMs } : {}),
      ...(options.qualityPolicy !== undefined ? { qualityPolicy: options.qualityPolicy } : {}),
    };
    const invocation = connection.invoke<SubscriptionAck>('SubscribeSignals', request);

    let ack: SubscriptionAck;
    try {
      ack = await raceAbort(invocation, signal);
    } catch (error) {
      this.#forget(handle);
      if (signal?.aborted && isAbortError(error)) {
        const acceptedEarly = handle.isAcknowledged;
        handle.terminate('closed');
        // The gateway may accept the request anyway: release it once the acceptance is known.
        if (acceptedEarly) {
          this.#unsubscribeOnServer(connection, subscriptionId);
        } else {
          invocation.then(
            (late) => {
              if (late.accepted) {
                this.#unsubscribeOnServer(connection, subscriptionId);
              }
            },
            () => undefined,
          );
        }
        throw abortReason(signal);
      }
      const mapped = this.#mapInvokeError(error, subscriptionId, connection);
      handle.terminate('closed', mapped);
      throw mapped;
    }

    if (handle.isTerminal) {
      // Disconnected, interrupted, closed by a delivery gap or overflowed before the invocation returned.
      this.#forget(handle);
      if (ack.accepted && handle.state !== 'faulted') {
        this.#unsubscribeOnServer(connection, subscriptionId);
      }
      throw (
        handle.closeError ??
        new MoavConnectionError(`The connection ended before subscription '${subscriptionId}' was acknowledged.`)
      );
    }
    if (!ack.accepted) {
      this.#forget(handle);
      const error = rejectionError(subscriptionId, ack.rejections);
      handle.terminate('closed', error);
      throw error;
    }

    handle.activate(ack);
    if (signal) {
      const onAbort = (): void => {
        void handle.unsubscribe();
      };
      signal.addEventListener('abort', onAbort, { once: true });
      void handle.closed.then(() => signal.removeEventListener('abort', onAbort));
    }
    return handle;
  }

  /**
   * Stops the real-time connection and closes every subscription handle. REST keeps working and `connect()` may be
   * called again.
   */
  async disconnect(options: CallOptions = {}): Promise<void> {
    this.#ensureNotDisposed();
    await raceAbort(this.#disconnect(), options.signal);
  }

  /**
   * Disposes the client: aborts in-flight REST calls, stops the connection, closes every handle. Idempotent; afterwards
   * every method rejects with `MoavDisposedError`.
   */
  dispose(): Promise<void> {
    if (!this.#disposing) {
      this.#state = 'disposed';
      this.#lifetime.abort(new MoavDisposedError());
      this.#disposing = this.#disconnect().then(() => {
        this.#catalogCache.clear();
      });
    }
    return this.#disposing;
  }

  // ---- Internals ----------------------------------------------------------------------------------------------------

  #isDisposed(): boolean {
    return this.#state === 'disposed';
  }

  #ensureNotDisposed(): void {
    if (this.#isDisposed()) {
      throw new MoavDisposedError();
    }
  }

  async #send<T>(request: RestRequest, options: CallOptions): Promise<T | undefined> {
    return (await this.#sendRaw<T>(request, options)).body;
  }

  async #sendRaw<T>(request: RestRequest, options: CallOptions): Promise<RestResponse<T>> {
    this.#ensureNotDisposed();
    const linked = linkSignals(options.signal, this.#lifetime.signal);
    try {
      return await this.#rest.send<T>({ ...request, signal: linked.signal });
    } finally {
      linked.dispose();
    }
  }

  async #page<T>(path: string, options: PageOptions): Promise<Page<T>> {
    const query = { providerId: options.providerId, limit: options.limit, cursor: options.cursor };
    return required(await this.#send<Page<T>>({ method: 'GET', path, query, idempotent: true }, options));
  }

  async *#iterate<T>(path: string, options: IterateOptions): AsyncGenerator<T, void, undefined> {
    let cursor: string | undefined;
    do {
      const page: Page<T> = await this.#page<T>(path, {
        providerId: options.providerId,
        limit: options.pageSize,
        cursor,
        signal: options.signal,
      });
      yield* page.items;
      cursor = page.hasMore ? page.nextCursor : undefined;
    } while (cursor !== undefined);
  }

  async #connect(): Promise<void> {
    const epoch = ++this.#epoch;
    this.#state = 'connecting';
    let connection: HubConnectionLike | undefined;
    try {
      const info = await this.getSystemInfo();
      if (!isCompatibleApiVersion(info.apiVersion)) {
        throw new MoavCompatibilityError(info.apiVersion, SUPPORTED_API_MAJOR);
      }
      this.#ensureCurrent(epoch);
      const headers: Record<string, string> =
        this.applicationId === undefined ? {} : { [APPLICATION_ID_HEADER]: this.applicationId };
      connection = this.#factory({ url: `${this.baseUrl}${HUB_PATH}`, headers, logger: this.#logger });
      this.#wire(connection);
      try {
        await connection.start();
      } catch (error) {
        throw new MoavConnectionError(`Could not start the real-time connection: ${describe(error)}`, { cause: error });
      }
      this.#ensureCurrent(epoch);
      this.#connection = connection;
      this.#state = 'connected';
    } catch (error) {
      if (connection && this.#connection !== connection) {
        await connection.stop().catch(() => undefined);
      }
      if (epoch === this.#epoch && !this.#isDisposed()) {
        this.#state = 'disconnected';
      }
      throw error;
    }
  }

  #ensureCurrent(epoch: number): void {
    if (this.#isDisposed()) {
      throw new MoavDisposedError();
    }
    if (epoch !== this.#epoch) {
      throw new MoavConnectionError('disconnect() was called while connecting.');
    }
  }

  #wire(connection: HubConnectionLike): void {
    const route = (subscriptionId: unknown): SubscriptionHandle | undefined =>
      this.#connection === connection && typeof subscriptionId === 'string'
        ? this.#subscriptions.get(subscriptionId)
        : undefined;
    connection.on('SubscriptionAck', (ack: SubscriptionAck) => {
      if (ack.accepted) {
        route(ack.subscriptionId)?.activate(ack);
      }
    });
    connection.on('Snapshot', (chunk: SnapshotChunk) => {
      route(chunk.subscriptionId)?.handleSnapshot(chunk);
    });
    connection.on('SnapshotComplete', (complete: SnapshotComplete) => {
      route(complete.subscriptionId)?.handleSnapshotComplete();
    });
    connection.on('SignalBatch', (batch: SignalBatch) => {
      const handle = route(batch.subscriptionId);
      if (handle) {
        handle.handleBatch(batch);
      } else {
        this.#logger?.debug?.(`moav: dropping batch for unknown subscription '${batch.subscriptionId}'`);
      }
    });
    connection.on('DeliveryGap', (gap: DeliveryGap) => {
      const handle = route(gap.subscriptionId);
      if (handle) {
        handle.handleDeliveryGap(gap);
        if (handle.isTerminal) {
          // The gateway closed the subscription; stop routing its ID.
          this.#forget(handle);
        }
      }
    });
    connection.onreconnecting((error) => {
      if (this.#connection !== connection) {
        return;
      }
      this.#state = 'reconnecting';
      // Gateway subscriptions are connection-scoped and M1 does not restore them: end every handle as interrupted.
      this.#closeAll(
        'interrupted',
        new MoavConnectionError('The real-time connection was interrupted; subscriptions are not recovered in M1.', {
          cause: error,
        }),
      );
    });
    connection.onreconnected(() => {
      if (this.#connection === connection && !this.#isDisposed()) {
        this.#state = 'connected';
      }
    });
    connection.onclose((error) => {
      if (this.#connection !== connection) {
        return;
      }
      this.#connection = undefined;
      if (!this.#isDisposed()) {
        this.#state = 'disconnected';
      }
      this.#closeAll(
        'interrupted',
        new MoavConnectionError(`The real-time connection closed${error ? `: ${error.message}` : '.'}`, {
          cause: error,
        }),
      );
    });
  }

  async #disconnect(): Promise<void> {
    this.#epoch++;
    const connection = this.#connection;
    this.#connection = undefined;
    if (!this.#isDisposed()) {
      this.#state = 'disconnected';
    }
    this.#closeAll('closed', new MoavConnectionError('The client disconnected.'));
    if (connection) {
      try {
        await connection.stop();
      } catch (error) {
        this.#logger?.warn?.(`moav: stopping the real-time connection failed: ${describe(error)}`);
      }
    }
  }

  /**
   * Ends every routed handle. A deliberate close (`closed`) completes acknowledged handles normally; pending handles
   * get `error` so their subscribe call rejects.
   */
  #closeAll(state: 'closed' | 'interrupted', error: Error): void {
    const handles = [...this.#subscriptions.values()];
    this.#subscriptions.clear();
    for (const handle of handles) {
      handle.terminate(state, state === 'closed' && handle.isAcknowledged ? undefined : error);
    }
  }

  #forget(handle: SubscriptionHandle): void {
    if (this.#subscriptions.get(handle.subscriptionId) === handle) {
      this.#subscriptions.delete(handle.subscriptionId);
    }
  }

  async #release(connection: HubConnectionLike, handle: SubscriptionHandle): Promise<void> {
    this.#forget(handle);
    if (this.#connection !== connection || connection.state !== 'Connected') {
      // The connection is gone; the gateway released the subscription with it.
      return;
    }
    try {
      await connection.invoke<boolean>('Unsubscribe', handle.subscriptionId);
    } catch (error) {
      this.#logger?.warn?.(`moav: Unsubscribe '${handle.subscriptionId}' failed: ${describe(error)}`);
    }
  }

  #unsubscribeOnServer(connection: HubConnectionLike, subscriptionId: string): void {
    if (connection.state === 'Connected') {
      connection.invoke<boolean>('Unsubscribe', subscriptionId).catch(() => undefined);
    }
  }

  #mapInvokeError(error: unknown, subscriptionId: string, connection: HubConnectionLike): Error {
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

function rejectionError(subscriptionId: string, rejections: readonly StreamRejection[]): MoavSubscriptionError {
  const first = rejections[0];
  const code = first && rejections.every((r) => r.code === first.code) ? first.code : 'VALIDATION_FAILED';
  const reasons = rejections.map((r) => `${streamKeyToString(r.stream)}: ${r.code}`).join('; ');
  return new MoavSubscriptionError(
    code,
    `Subscription '${subscriptionId}' was rejected${reasons ? ` (${reasons})` : ''}.`,
    subscriptionId,
    rejections,
  );
}

/** Wire form of a stream key: omits an undefined/null entity. */
function wireKey(key: StreamKey): StreamKey {
  const entityId: string | null | undefined = key.entityId;
  return entityId === undefined || entityId === null
    ? { providerId: key.providerId, signalId: key.signalId }
    : { providerId: key.providerId, entityId, signalId: key.signalId };
}

function required<T>(body: T | undefined): T {
  if (body === undefined) {
    throw new MoavConnectionError('The gateway returned an empty response body.');
  }
  return body;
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
