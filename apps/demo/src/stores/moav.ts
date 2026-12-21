import {
  CommunicationClient,
  MoavConnectionError,
  MoavDeliveryGapError,
  sameStream,
  streamKeyToString,
} from '@moav/client';
import type {
  CatalogManifest,
  ConnectionState,
  CurrentSignalState,
  SignalDescriptor,
  SignalObservation,
  SignalSubscription,
  StreamKey,
  SubscriptionState,
} from '@moav/client';
import { defineStore } from 'pinia';
import { computed, ref, shallowRef } from 'vue';
import {
  compareSequence,
  EMPTY_SELECTION,
  entityOptions,
  findSignal,
  reconcileSelection,
  requiresEntity,
  resolveStream,
  streamInCatalog,
  signalOptions,
  sourceOptions,
} from '../catalog';
import type { Selection } from '../catalog';
import { APPLICATION_ID } from '../config';
import { describeError, formatValue } from '../format';

/** Connection state shown to the user. */
export type LinkStatus = 'connecting' | 'connected' | 'interrupted' | 'disconnected';

/** State of the live stream panel: the SDK handle state, plus states owned by the application. */
export type StreamStatus =
  'idle' | 'waitingForConnection' | 'waitingForCatalog' | 'resubscribing' | 'failed' | SubscriptionState;

/**
 * The SDK has no connection-state event, so the store reads `connectionState` on this interval. Handle events
 * (interruption, delivery gap) update the state immediately; polling covers the time without a subscription.
 */
export const CONNECTION_POLL_MS = 500;

/** How many times a delivery gap triggers a new subscription before the stream is reported as failed. */
export const GAP_RESUBSCRIBE_LIMIT = 1;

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

interface ActiveSubscription {
  readonly epoch: number;
  readonly key: StreamKey;
  readonly abort: AbortController;
  handle?: SignalSubscription;
}

/** One shared SDK client for the whole application, plus catalog, selection and live stream state. */
export const useMoavStore = defineStore('moav', () => {
  // Not reactive: the client and handles are owned here and never exposed to templates.
  let client: CommunicationClient | undefined;
  let poll: ReturnType<typeof setInterval> | undefined;
  let active: ActiveSubscription | undefined;
  let desired: StreamKey | undefined;
  let epoch = 0;
  let gapResubscribes = 0;
  /**
   * True only when `catalog` was loaded while connected, on the current connection epoch. A catalog loaded while
   * connecting, reconnecting or disconnected is shown but never current, so onConnected always revalidates it.
   */
  let catalogCurrent = false;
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

  const baseUrl = ref<string | null>(null);
  const started = ref(false);
  const connectionState = ref<ConnectionState>('disconnected');
  const connectionError = ref<string | null>(null);
  const catalog = shallowRef<CatalogManifest | null>(null);
  const catalogError = ref<string | null>(null);
  const selection = ref<Selection>(EMPTY_SELECTION);
  const stream = shallowRef<StreamKey | null>(null);
  const streamStatus = ref<StreamStatus>('idle');
  const streamError = ref<string | null>(null);
  const notice = ref<string | null>(null);
  const accepted = shallowRef<{ observation: SignalObservation; descriptor: SignalDescriptor } | null>(null);
  const latest = computed(() => accepted.value?.observation ?? null);
  const displayedValue = computed(() => {
    const reading = accepted.value;
    return reading ? formatValue(reading.observation, reading.descriptor.unit) : null;
  });
  const snapshotState = shallowRef<CurrentSignalState | null>(null);
  const updates = ref(0);
  /** True while the shown observation belongs to a subscription that has ended (interrupted, gap or failure). */
  const stale = ref(false);

  const linkStatus = computed<LinkStatus>(() => linkStatusOf(connectionState.value));
  const sources = computed(() => (catalog.value ? sourceOptions(catalog.value) : []));
  const entities = computed(() => (catalog.value ? entityOptions(catalog.value, selection.value.providerId) : []));
  const signals = computed(() => (catalog.value ? signalOptions(catalog.value, selection.value.providerId) : []));
  const selectedSignal = computed(() =>
    catalog.value ? findSignal(catalog.value, selection.value.providerId, selection.value.signalId) : undefined,
  );
  /** Current catalog descriptor, which may differ from the one accepted with the last reading. */
  const streamSignal = computed(() =>
    catalog.value && stream.value
      ? findSignal(catalog.value, stream.value.providerId, stream.value.signalId)
      : undefined,
  );
  const entityRequired = computed(() =>
    catalog.value && selectedSignal.value ? requiresEntity(catalog.value, selectedSignal.value) : true,
  );
  const selectedStream = computed<StreamKey | null>(() =>
    catalog.value ? (resolveStream(catalog.value, selection.value) ?? null) : null,
  );

  // ---- Lifecycle ----------------------------------------------------------------------------------------------------

  /**
   * Creates the shared client, loads the catalog and opens the real-time connection. Idempotent. Waits for a pending
   * `stop()` first, so a restart never reuses a client that is being disposed.
   */
  async function start(options: StartOptions): Promise<void> {
    lastOptions = options;
    if (stopping) {
      await stopping;
    }
    if (client) {
      return;
    }
    baseUrl.value = options.baseUrl;
    connectAttempts = 0;
    client = new CommunicationClient({
      baseUrl: options.baseUrl,
      applicationId: options.applicationId ?? APPLICATION_ID,
    });
    started.value = true;
    poll = setInterval(refreshConnectionState, CONNECTION_POLL_MS);
    const owner = client;
    await Promise.all([loadCatalog(), connect()]);
    if (client === owner && owner.connectionState !== 'connected' && catalog.value === null && !catalogError.value) {
      // The failed connect invalidated the start-up catalog load; load it again so the catalog can still be browsed.
      await loadCatalog();
    }
  }

  /**
   * Starts again after `stop()` (for example when the page is restored from the back/forward cache): waits for the
   * pending teardown, recreates the client and subscribes the selected stream again.
   */
  async function resume(options?: StartOptions): Promise<void> {
    const startOptions = options ?? lastOptions;
    if (!startOptions) {
      return;
    }
    if (stopping) {
      await stopping;
    }
    const key = selectedStream.value;
    const starting = start(startOptions);
    if (key) {
      watchStream(key);
    }
    await starting;
  }

  /** Releases the subscription and disposes the client. Concurrent calls share one teardown. */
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
    const mine = ++epoch;
    desired = undefined;
    const current = client;
    client = undefined;
    started.value = false;
    invalidateCatalog();
    if (poll !== undefined) {
      clearInterval(poll);
      poll = undefined;
    }
    await release();
    if (current) {
      await current.dispose();
    }
    connectionState.value = 'disconnected';
    if (mine === epoch) {
      // Only when no stream was requested during the teardown (that request now waits for the next client).
      stream.value = null;
      streamStatus.value = 'idle';
      clearData();
    }
  }

  /**
   * Loads (or revalidates, with the SDK's ETag cache) the catalog and reconciles the selection. Concurrent calls share
   * one request. Resolves to whether the catalog is now current.
   */
  function loadCatalog(): Promise<boolean> {
    const owner = client;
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
    const stillCurrent = (): boolean => client === owner && catalogEpoch === epochAtStart && sequence > catalogApplied;
    const promise = (async (): Promise<boolean> => {
      let manifest: CatalogManifest;
      try {
        manifest = await owner.getCatalog();
      } catch (error) {
        if (stillCurrent()) {
          catalogError.value = describeError(error);
        }
        return false;
      }
      if (!stillCurrent()) {
        return false;
      }
      catalogApplied = sequence;
      // Current only if requested and answered while connected on this epoch (the epoch changes on every drop).
      const current = connected && owner.connectionState === 'connected';
      applyCatalog(manifest, current);
      return current;
    })().finally(() => {
      if (catalogLoading?.promise === promise) {
        catalogLoading = undefined;
      }
    });
    catalogLoading = { epoch: epochAtStart, owner, connected, promise };
    return promise;
  }

  /**
   * Applies a current catalog. Auto-selection happens only on the first load. A wanted stream that the catalog no longer
   * has is released here, synchronously, before the view's selection watcher runs, so nothing can replace it with
   * another stream; the user has to pick again.
   */
  function applyCatalog(manifest: CatalogManifest, current: boolean): void {
    const previous = catalog.value;
    const before = selection.value;
    // The exact stream the user chose: the wanted stream, or the key the selection resolved to under the old catalog.
    const chosen = desired ?? (previous ? resolveStream(previous, before) : undefined);
    catalog.value = manifest;
    const retained = accepted.value?.descriptor;
    if (
      stale.value &&
      retained &&
      (retained.unit !== streamSignal.value?.unit || retained.valueType !== streamSignal.value?.valueType)
    ) {
      clearData();
    }
    catalogError.value = null;
    catalogCurrent = current;
    let next = reconcileSelection(manifest, before, { autoSelect: previous === null });
    // Rule: if that exact key (provider, entity, signal) is not a numeric stream of the new catalog, for whatever reason
    // (signal, entity or source removed, type changed, report scope changed), the signal selection is cleared. A new
    // key is never derived from what remains of the selection; the user picks again.
    const lost = chosen && !streamInCatalog(manifest, chosen) ? chosen : undefined;
    if (lost) {
      next = { ...next, signalId: null };
    }
    selection.value = next;
    if (lost) {
      // Release synchronously, before the view's selection watcher runs.
      watchStream(null);
      notice.value = `${streamKeyToString(lost)} is no longer a numeric stream in the catalog; pick another stream`;
    } else if (before.signalId !== null && next.signalId === null) {
      notice.value = 'The selected stream is no longer in the catalog; pick another stream';
    }
  }

  function invalidateCatalog(): void {
    catalogCurrent = false;
    catalogEpoch++;
  }

  /** Retry button for the catalog: loads it and resumes the selected stream once it is current. */
  async function retryCatalog(): Promise<void> {
    const owner = client;
    await loadCatalog();
    if (client === owner) {
      resumeStream();
    }
  }

  /** Opens the real-time connection (again). Subscribes the selected stream once connected. */
  async function connect(): Promise<void> {
    if (!client) {
      return;
    }
    const owner = client;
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
    if (client !== owner) {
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
    if (!client) {
      await resume();
      return;
    }
    // A successful connect revalidates the catalog (onConnected). If it fails, still try to load a missing catalog.
    await connect();
    if (client && client.connectionState !== 'connected' && catalog.value === null) {
      await loadCatalog();
    }
  }

  function refreshConnectionState(): void {
    if (!client) {
      return;
    }
    const previous = connectionState.value;
    const state = client.connectionState;
    connectionState.value = state;
    if (state !== previous && (state === 'reconnecting' || state === 'disconnected' || state === 'disposed')) {
      // Connection lost or attempt failed: the gateway may come back as a new session with another catalog revision.
      invalidateCatalog();
    }
    if (state === 'connected' && previous !== 'connected') {
      void onConnected();
    }
  }

  /**
   * After a (re)connect: revalidate the catalog first, then resume the selected stream with current metadata. Never
   * subscribes with a catalog that may belong to a previous gateway session.
   */
  async function onConnected(): Promise<void> {
    const owner = client;
    if (!catalogCurrent) {
      await loadCatalog();
    }
    if (client === owner) {
      resumeStream();
    }
  }

  /**
   * Subscribes the wanted stream again if it has no subscription, the connection is up and the catalog is current.
   * Decides from the state at call time, never from the outcome of an earlier request.
   */
  function resumeStream(): void {
    if (!client || client.connectionState !== 'connected' || !desired || active) {
      return;
    }
    if (!catalogCurrent || !catalog.value) {
      streamStatus.value = 'waitingForCatalog';
      return;
    }
    if (!streamInCatalog(catalog.value, desired)) {
      // applyCatalog releases such a stream; kept as a guard.
      const lost = desired;
      watchStream(null);
      notice.value = `${streamKeyToString(lost)} is no longer a numeric stream in the catalog; pick another stream`;
      return;
    }
    void resubscribe();
  }

  // ---- Selection ----------------------------------------------------------------------------------------------------

  function select(change: Partial<Selection>): void {
    const next = { ...selection.value, ...change };
    selection.value = catalog.value ? reconcileSelection(catalog.value, next) : next;
  }

  function selectSource(providerId: string | null): void {
    select({ providerId, entityId: null, signalId: null });
  }

  function selectEntity(entityId: string | null): void {
    select({ entityId });
  }

  function selectSignal(signalId: string | null): void {
    select({ signalId });
  }

  /** Resubscribe button: subscribes the current stream again after a failure. */
  function retryStream(): void {
    gapResubscribes = 0;
    streamError.value = null;
    void resubscribe();
  }

  // ---- Live stream --------------------------------------------------------------------------------------------------

  /**
   * Shows `key` live: releases the previous subscription and subscribes with a snapshot. `null` releases the current
   * subscription (selection cleared or the view unmounted).
   */
  function watchStream(key: StreamKey | null): void {
    if (key ? desired && sameStream(key, desired) : !desired) {
      return;
    }
    desired = key ?? undefined;
    gapResubscribes = 0;
    notice.value = null;
    streamError.value = null;
    clearData();
    void resubscribe();
  }

  /** Forgets the shown observation; a new subscription delivers current state through its snapshot. */
  function clearData(): void {
    accepted.value = null;
    snapshotState.value = null;
    updates.value = 0;
    stale.value = false;
  }

  async function resubscribe(): Promise<void> {
    const mine = ++epoch;
    await release();
    if (mine !== epoch) {
      return;
    }
    const key = desired;
    stream.value = key ?? null;
    // Nothing from a previous subscription (or gateway session) may be shown as live under the new one.
    clearData();
    if (!key) {
      streamStatus.value = 'idle';
      return;
    }
    if (!client || client.connectionState !== 'connected' || !catalogCurrent) {
      // onConnected / retryCatalog subscribe once the connection is up and the catalog revalidated.
      streamStatus.value = client?.connectionState === 'connected' ? 'waitingForCatalog' : 'waitingForConnection';
      return;
    }
    await subscribe(client, mine, key);
  }

  async function subscribe(owner: CommunicationClient, mine: number, key: StreamKey): Promise<void> {
    const subscription: ActiveSubscription = { epoch: mine, key, abort: new AbortController() };
    active = subscription;
    if (streamStatus.value !== 'resubscribing') {
      streamStatus.value = 'pending';
    }
    let handle: SignalSubscription;
    try {
      handle = await owner.subscribeSignals({
        streams: [key],
        delivery: 'everyObservation',
        includeSnapshot: true,
        signal: subscription.abort.signal,
      });
    } catch (error) {
      if (subscription.abort.signal.aborted) {
        return;
      }
      if (active === subscription) {
        active = undefined;
      }
      if (mine === epoch) {
        if (error instanceof MoavDeliveryGapError) {
          // The gateway lost observations while the subscription was initializing and closed it.
          recoverFromGap(error);
        } else if (error instanceof MoavConnectionError) {
          streamStatus.value = 'waitingForConnection';
          refreshConnectionState();
        } else {
          streamStatus.value = 'failed';
          streamError.value = describeError(error);
        }
      }
      return;
    }
    if (active !== subscription) {
      await handle.unsubscribe();
      return;
    }
    subscription.handle = handle;
    attach(subscription, handle);
  }

  function attach(subscription: ActiveSubscription, handle: SignalSubscription): void {
    const current = (): boolean => active === subscription;
    handle.onBatch((batch) => {
      if (!current()) {
        return;
      }
      for (const observation of batch.observations) {
        if (sameStream(observation, subscription.key)) {
          accept(observation);
          gapResubscribes = 0;
        }
      }
      streamStatus.value = handle.state;
    });
    handle.onError((error) => {
      if (current()) {
        onStreamError(handle, error);
      }
    });
    handle.snapshot.then(
      (states) => {
        if (!current()) {
          return;
        }
        const state = states.find((s) => sameStream(s, subscription.key)) ?? null;
        snapshotState.value = state;
        if (state?.latest) {
          accept(state.latest);
        }
        streamStatus.value = handle.state;
      },
      () => undefined,
    );
    void handle.closed.then((info) => {
      if (current()) {
        active = undefined;
        streamStatus.value = info.state;
        stale.value = latest.value !== null;
      }
    });
    streamStatus.value = handle.state;
    if (notice.value?.endsWith('resubscribing')) {
      notice.value = notice.value.replace(/resubscribing$/, 'resubscribed');
    }
  }

  function accept(observation: SignalObservation): void {
    const previous = latest.value;
    if (
      previous &&
      previous.gatewaySessionId === observation.gatewaySessionId &&
      compareSequence(observation.ingestionSequence, previous.ingestionSequence) <= 0
    ) {
      return;
    }
    const descriptor = streamSignal.value;
    if (!descriptor) {
      return;
    }
    accepted.value = { observation, descriptor };
    stale.value = false;
    updates.value++;
  }

  function onStreamError(handle: SignalSubscription, error: Error): void {
    if (active?.handle === handle) {
      active = undefined;
    }
    stale.value = latest.value !== null;
    if (error instanceof MoavDeliveryGapError) {
      recoverFromGap(error);
      return;
    }
    if (error instanceof MoavConnectionError) {
      // The connection dropped; M1 handles do not recover. Subscribe again when the connection is back.
      streamStatus.value = 'interrupted';
      refreshConnectionState();
      return;
    }
    streamStatus.value = 'failed';
    streamError.value = describeError(error);
  }

  /**
   * Delivery-gap recovery, for a gap reported on a live handle and for a subscribe call rejected with a gap: subscribe
   * once more with a snapshot; a repeated gap (before any observation arrives) is shown as an error with Resubscribe.
   */
  function recoverFromGap(error: MoavDeliveryGapError): void {
    if (gapResubscribes < GAP_RESUBSCRIBE_LIMIT) {
      gapResubscribes++;
      notice.value = `Delivery gap (${error.gap.lost} observations lost), resubscribing`;
      streamStatus.value = 'resubscribing';
      void resubscribe();
    } else {
      notice.value = `Delivery gap (${error.gap.lost} observations lost)`;
      streamStatus.value = 'failed';
      streamError.value = `The subscription lost observations again after resubscribing: ${describeError(error)}`;
    }
  }

  async function release(): Promise<void> {
    const current = active;
    active = undefined;
    if (!current) {
      return;
    }
    current.abort.abort();
    if (current.handle) {
      try {
        await current.handle.unsubscribe();
      } catch {
        // The handle is already gone (connection lost or client disposed).
      }
    }
  }

  return {
    baseUrl,
    started,
    connectionState,
    connectionError,
    catalog,
    catalogError,
    selection,
    stream,
    streamStatus,
    streamError,
    notice,
    latest,
    displayedValue,
    snapshotState,
    updates,
    stale,
    linkStatus,
    sources,
    entities,
    signals,
    selectedSignal,
    streamSignal,
    entityRequired,
    selectedStream,
    start,
    resume,
    stop,
    loadCatalog,
    retryCatalog,
    connect,
    reconnect,
    refreshConnectionState,
    selectSource,
    selectEntity,
    selectSignal,
    watchStream,
    retryStream,
  };
});
