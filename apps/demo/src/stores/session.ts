import { CommunicationClient, MoavApiError } from '@moav/client';
import type { CatalogManifest, ConnectionState, HealthSubscription, SystemHealth } from '@moav/client';
import { defineStore } from 'pinia';
import { computed, ref, shallowRef } from 'vue';
import { APPLICATION_ID } from '../config';
import { describeError } from '../format';

/** Connection state shown to the user. */
export type LinkStatus = 'connecting' | 'connected' | 'interrupted' | 'disconnected';

export interface StartOptions {
  readonly baseUrl: string;
  readonly applicationId?: string;
}

export function linkStatusOf(state: ConnectionState): LinkStatus {
  switch (state) {
    case 'connecting':
      return 'connecting';
    case 'connected':
      return 'connected';
    case 'reconnecting':
      return 'interrupted';
    case 'disconnected':
    case 'disposed':
      return 'disconnected';
  }
}

/** How long to wait before asking again while the gateway's provider starts. */
export const PROVIDER_START_RETRY_MS = 1000;

/** How long to wait before subscribing health again after it ended or was refused while connected. */
export const HEALTH_RETRY_MS = 2000;

/** A gateway that has just started accepts connections before its provider has published a catalog. */
export function isProviderStarting(error: unknown): boolean {
  return error instanceof MoavApiError && error.code === 'PROVIDER_UNAVAILABLE';
}

/**
 * What a feature store does around the shared client's lifecycle. Register with `extend`; every callback is optional.
 */
export interface SessionHooks {
  /** A catalog was applied. Runs synchronously, before any view watcher sees the new catalog. */
  onCatalog?(catalog: CatalogManifest, previous: CatalogManifest | null): void;
  /** Connected (again) and the catalog revalidation was attempted, or a catalog retry finished. */
  onReady?(): void;
  /**
   * The client is about to be disposed: release owned handles here. The returned function, if any, runs after the
   * disposal.
   */
  onStopping?(): Promise<(() => void) | undefined>;
  /** The client is being created again by `resume()`. */
  onResume?(): void;
}

/**
 * The one SDK client of the application, with its connection state, catalog and system health. Features reach the
 * gateway only through `client()` and release what they subscribe themselves.
 */
export const useSessionStore = defineStore('session', () => {
  // Not reactive: the client and its handles are owned here and never exposed to templates.
  let owned: CommunicationClient | undefined;
  let offConnection: (() => void) | undefined;
  const hooks: SessionHooks[] = [];
  /** Incremented whenever the connection drops or a new attempt starts; older requests are then ignored. */
  let catalogEpoch = 0;
  /** Connection attempts made by the current client. */
  let connectAttempts = 0;
  /** Order of catalog requests; a response never replaces the response to a later request. */
  let catalogRequests = 0;
  let catalogApplied = 0;
  let catalogLoading:
    | {
        readonly epoch: number;
        readonly owner: CommunicationClient;
        readonly connected: boolean;
        readonly promise: Promise<boolean>;
      }
    | undefined;
  let stopping: Promise<void> | undefined;
  let lastOptions: StartOptions | undefined;
  let healthWatch: HealthSubscription | undefined;
  let healthOwner: CommunicationClient | undefined;
  let healthPending = false;

  const baseUrl = ref<string | null>(null);
  const started = ref(false);
  const connectionState = ref<ConnectionState>('disconnected');
  const connectionError = ref<string | null>(null);
  const catalog = shallowRef<CatalogManifest | null>(null);
  const catalogError = ref<string | null>(null);
  /**
   * True only when `catalog` was loaded while connected, on the current connection epoch. A catalog loaded while
   * connecting, reconnecting or disconnected is shown but never current, so a (re)connect always revalidates it.
   */
  const catalogCurrent = ref(false);
  /** Changes every time a connection is established, including every reconnect. */
  const epoch = ref(0);
  const reportedHealth = shallowRef<SystemHealth | null>(null);

  const linkStatus = computed<LinkStatus>(() => linkStatusOf(connectionState.value));
  const catalogRevision = computed(() => catalog.value?.revision ?? null);
  /** System health, or `null` while it is unknown (not connected, or not reported yet). */
  const health = computed(() => (connectionState.value === 'connected' ? reportedHealth.value : null));

  /** The shared client, or `undefined` while stopped. Watch `epoch` to learn when to subscribe again. */
  function client(): CommunicationClient | undefined {
    return owned;
  }

  function extend(extension: SessionHooks): void {
    hooks.push(extension);
  }

  /**
   * Creates the shared client, loads the catalog and opens the real-time connection. Idempotent. Waits for a pending
   * `stop()` first, so a restart never reuses a client that is being disposed.
   */
  async function start(options: StartOptions): Promise<void> {
    lastOptions = options;
    if (stopping) {
      await stopping;
    }
    if (owned) {
      return;
    }
    baseUrl.value = options.baseUrl;
    connectAttempts = 0;
    owned = new CommunicationClient({
      baseUrl: options.baseUrl,
      applicationId: options.applicationId ?? APPLICATION_ID,
    });
    started.value = true;
    offConnection = owned.onConnectionStateChange(applyConnectionState);
    const owner = owned;
    await Promise.all([loadCatalog(), connect()]);
    if (owned === owner && owner.connectionState !== 'connected' && catalog.value === null && !catalogError.value) {
      // The failed connect invalidated the start-up catalog load; load it again so the catalog can still be browsed.
      await loadCatalog();
    }
  }

  /**
   * Starts again after `stop()` (for example when the page is restored from the back/forward cache): waits for the
   * pending teardown and recreates the client; features subscribe again through `onResume`.
   */
  async function resume(options?: StartOptions): Promise<void> {
    const startOptions = options ?? lastOptions;
    if (!startOptions) {
      return;
    }
    if (stopping) {
      await stopping;
    }
    const starting = start(startOptions);
    for (const hook of hooks) {
      hook.onResume?.();
    }
    await starting;
  }

  /** Lets features release their handles, then disposes the client. Concurrent calls share one teardown. */
  function stop(): Promise<void> {
    if (!stopping) {
      const teardown = teardownClient().finally(() => {
        if (stopping === teardown) {
          stopping = undefined;
        }
      });
      stopping = teardown;
    }
    return stopping;
  }

  async function teardownClient(): Promise<void> {
    const current = owned;
    owned = undefined;
    started.value = false;
    invalidateCatalog();
    offConnection?.();
    offConnection = undefined;
    healthWatch = undefined;
    healthOwner = undefined;
    healthPending = false;
    reportedHealth.value = null;
    // A feature that fails to release must not keep the client alive: the disposal releases everything anyway.
    const released = await Promise.allSettled(hooks.map((hook) => hook.onStopping?.()));
    if (current) {
      await current.dispose();
    }
    connectionState.value = 'disconnected';
    for (const result of released) {
      if (result.status === 'fulfilled') {
        result.value?.();
      }
    }
  }

  /**
   * Loads (or revalidates, with the SDK's ETag cache) the catalog. Concurrent calls share one request. Resolves to
   * whether the catalog is now current.
   */
  function loadCatalog(): Promise<boolean> {
    const owner = owned;
    if (!owner) {
      return Promise.resolve(false);
    }
    const connected = owner.connectionState === 'connected';
    // Share an in-flight request of the same client and epoch, unless only a request made while connected will do.
    if (
      catalogLoading?.epoch === catalogEpoch &&
      catalogLoading.owner === owner &&
      (catalogLoading.connected || !connected)
    ) {
      return catalogLoading.promise;
    }
    const epochAtStart = catalogEpoch;
    const sequence = ++catalogRequests;
    // A response (or error) belongs to the client and connection epoch that requested it, and never replaces the answer
    // to a later request; a stale one changes nothing.
    const stillCurrent = (): boolean => owned === owner && catalogEpoch === epochAtStart && sequence > catalogApplied;
    const promise = (async (): Promise<boolean> => {
      let manifest: CatalogManifest;
      try {
        manifest = await owner.getCatalog();
      } catch (error) {
        if (stillCurrent()) {
          catalogError.value = describeError(error);
          if (connected && isProviderStarting(error)) {
            setTimeout(() => {
              if (owned === owner && catalogEpoch === epochAtStart && !catalogCurrent.value) void retryCatalog();
            }, PROVIDER_START_RETRY_MS);
          }
        }
        return false;
      }
      if (!stillCurrent()) {
        return false;
      }
      catalogApplied = sequence;
      // Current only if requested and answered while connected on this epoch (the epoch changes on every drop).
      const current = connected && owner.connectionState === 'connected';
      const previous = catalog.value;
      catalog.value = manifest;
      catalogError.value = null;
      catalogCurrent.value = current;
      for (const hook of hooks) {
        hook.onCatalog?.(manifest, previous);
      }
      return current;
    })().finally(() => {
      if (catalogLoading?.promise === promise) {
        catalogLoading = undefined;
      }
    });
    catalogLoading = { epoch: epochAtStart, owner, connected, promise };
    return promise;
  }

  function invalidateCatalog(): void {
    catalogCurrent.value = false;
    catalogEpoch++;
  }

  function ready(): void {
    for (const hook of hooks) {
      hook.onReady?.();
    }
  }

  /** Retry button for the catalog: loads it and lets features resume once it is current. */
  async function retryCatalog(): Promise<void> {
    const owner = owned;
    await loadCatalog();
    if (owned === owner) {
      ready();
    }
  }

  /** Opens the real-time connection (again). */
  async function connect(): Promise<void> {
    if (!owned) {
      return;
    }
    const owner = owned;
    if (connectAttempts++ > 0) {
      // A new attempt may reach a restarted gateway: the catalog must be revalidated once it connects.
      invalidateCatalog();
    }
    const attempt = owner.connect();
    refreshConnectionState();
    let failure: string | null = null;
    try {
      await attempt;
    } catch (error) {
      failure = describeError(error);
    }
    if (owned !== owner) {
      // Stopped (or restarted) meanwhile: this attempt's outcome is stale.
      return;
    }
    connectionError.value = failure;
    if (failure !== null) {
      invalidateCatalog();
    }
    refreshConnectionState();
  }

  /**
   * Reconnect button: reloads a missing catalog and reopens the connection. After `stop()` (page hidden, then
   * restored) it starts the client again with the last options.
   */
  async function reconnect(): Promise<void> {
    if (!owned) {
      await resume();
      return;
    }
    // A successful connect revalidates the catalog (onConnected). If it fails, still try to load a missing catalog.
    await connect();
    if (owned && owned.connectionState !== 'connected' && catalog.value === null) {
      await loadCatalog();
    }
  }

  function refreshConnectionState(): void {
    if (!owned) {
      return;
    }
    applyConnectionState(owned.connectionState);
  }

  function applyConnectionState(state: ConnectionState): void {
    const previous = connectionState.value;
    connectionState.value = state;
    if (state !== previous && (state === 'reconnecting' || state === 'disconnected' || state === 'disposed')) {
      // Connection lost or attempt failed: the gateway may come back as a new session with another catalog revision.
      invalidateCatalog();
    }
    if (state === 'connected' && previous !== 'connected') {
      epoch.value++;
      void onConnected();
    }
  }

  /**
   * After a (re)connect: revalidate the catalog first, then let features resume with current metadata. Never lets them
   * subscribe with a catalog that may belong to a previous gateway session.
   */
  async function onConnected(): Promise<void> {
    const owner = owned;
    if (owner) {
      void watchHealth(owner);
    }
    if (!catalogCurrent.value) {
      await loadCatalog();
    }
    if (owned === owner) {
      ready();
    }
  }

  /**
   * One health subscription per client. The SDK restores it after an automatic reconnect; after a lost connection it
   * has ended and is opened again here.
   */
  async function watchHealth(owner: CommunicationClient): Promise<void> {
    const alive = healthWatch && healthWatch.state !== 'closed' && healthWatch.state !== 'faulted';
    if (healthOwner === owner && (healthPending || alive)) {
      return;
    }
    healthOwner = owner;
    healthPending = true;
    healthWatch = undefined;
    reportedHealth.value = null;
    try {
      const watch = await owner.subscribeHealth((report) => {
        if (owned === owner) {
          reportedHealth.value = report;
        }
      });
      if (healthOwner === owner) {
        healthWatch = watch;
        // The SDK ends the watch when it cannot restore it: what it last reported is then not current any more.
        void watch.closed.then(() => {
          if (owned !== owner || healthWatch !== watch) {
            return;
          }
          healthWatch = undefined;
          reportedHealth.value = null;
          retryHealth(owner);
        });
      }
    } catch {
      // Health stays unknown until the retry, or the next connection, succeeds.
      retryHealth(owner);
    } finally {
      if (healthOwner === owner) {
        healthPending = false;
      }
    }
  }

  /** While disconnected nothing is scheduled: the next connection subscribes. */
  function retryHealth(owner: CommunicationClient): void {
    if (owned !== owner || owner.connectionState !== 'connected') {
      return;
    }
    setTimeout(() => {
      if (owned === owner && owner.connectionState === 'connected') {
        void watchHealth(owner);
      }
    }, HEALTH_RETRY_MS);
  }

  return {
    baseUrl,
    started,
    connectionState,
    connectionError,
    catalog,
    catalogError,
    catalogCurrent,
    catalogRevision,
    epoch,
    health,
    linkStatus,
    client,
    extend,
    start,
    resume,
    stop,
    loadCatalog,
    retryCatalog,
    connect,
    reconnect,
    refreshConnectionState,
  };
});
