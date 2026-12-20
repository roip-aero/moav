import { CommunicationClient, MoavConnectionError, MoavDeliveryGapError, sameStream } from '@moav/client';
import type {
  CatalogManifest,
  ConnectionState,
  CurrentSignalState,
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
  signalOptions,
  sourceOptions,
} from '../catalog';
import type { Selection } from '../catalog';
import { APPLICATION_ID } from '../config';
import { describeError } from '../format';

/** Connection state shown to the user. */
export type LinkStatus = 'connecting' | 'connected' | 'interrupted' | 'disconnected';

/** State of the live stream panel: the SDK handle state, plus states owned by the application. */
export type StreamStatus = 'idle' | 'waitingForConnection' | 'resubscribing' | 'failed' | SubscriptionState;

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
  let hasConnected = false;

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
  const latest = shallowRef<SignalObservation | null>(null);
  const snapshotState = shallowRef<CurrentSignalState | null>(null);
  const updates = ref(0);

  const linkStatus = computed<LinkStatus>(() => linkStatusOf(connectionState.value));
  const sources = computed(() => (catalog.value ? sourceOptions(catalog.value) : []));
  const entities = computed(() => (catalog.value ? entityOptions(catalog.value, selection.value.providerId) : []));
  const signals = computed(() => (catalog.value ? signalOptions(catalog.value, selection.value.providerId) : []));
  const selectedSignal = computed(() =>
    catalog.value ? findSignal(catalog.value, selection.value.providerId, selection.value.signalId) : undefined,
  );
  /** Descriptor of the stream being shown (for its unit), looked up from the catalog. */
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

  /** Creates the shared client, loads the catalog and opens the real-time connection. Idempotent. */
  async function start(options: StartOptions): Promise<void> {
    if (client) {
      return;
    }
    baseUrl.value = options.baseUrl;
    client = new CommunicationClient({
      baseUrl: options.baseUrl,
      applicationId: options.applicationId ?? APPLICATION_ID,
    });
    started.value = true;
    poll = setInterval(refreshConnectionState, CONNECTION_POLL_MS);
    await Promise.all([loadCatalog(), connect()]);
  }

  /** Releases the subscription and disposes the client. */
  async function stop(): Promise<void> {
    epoch++;
    desired = undefined;
    await release();
    if (poll !== undefined) {
      clearInterval(poll);
      poll = undefined;
    }
    const current = client;
    client = undefined;
    started.value = false;
    hasConnected = false;
    if (current) {
      await current.dispose();
    }
    connectionState.value = 'disconnected';
    stream.value = null;
    streamStatus.value = 'idle';
  }

  async function loadCatalog(): Promise<void> {
    if (!client) {
      return;
    }
    try {
      const manifest = await client.getCatalog();
      catalog.value = manifest;
      catalogError.value = null;
      selection.value = reconcileSelection(manifest, selection.value);
    } catch (error) {
      catalogError.value = describeError(error);
    }
  }

  /** Opens the real-time connection (again). Subscribes the selected stream once connected. */
  async function connect(): Promise<void> {
    if (!client) {
      return;
    }
    const attempt = client.connect();
    refreshConnectionState();
    try {
      await attempt;
      connectionError.value = null;
    } catch (error) {
      connectionError.value = describeError(error);
    }
    refreshConnectionState();
  }

  /** Reconnect button: reloads a missing catalog and reopens the connection. */
  async function reconnect(): Promise<void> {
    await Promise.all([catalog.value ? Promise.resolve() : loadCatalog(), connect()]);
  }

  function refreshConnectionState(): void {
    if (!client) {
      return;
    }
    const previous = connectionState.value;
    const state = client.connectionState;
    connectionState.value = state;
    if (state === 'connected' && previous !== 'connected') {
      onConnected();
    }
  }

  function onConnected(): void {
    if (hasConnected) {
      // Reconnected: the gateway may have restarted with a new catalog revision; revalidate it (ETag).
      void loadCatalog();
    }
    hasConnected = true;
    if (desired && !active) {
      void resubscribe();
    }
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
    if (key && desired && sameStream(key, desired)) {
      return;
    }
    desired = key ?? undefined;
    gapResubscribes = 0;
    notice.value = null;
    streamError.value = null;
    latest.value = null;
    snapshotState.value = null;
    updates.value = 0;
    void resubscribe();
  }

  async function resubscribe(): Promise<void> {
    const mine = ++epoch;
    await release();
    if (mine !== epoch) {
      return;
    }
    const key = desired;
    stream.value = key ?? null;
    if (!key) {
      streamStatus.value = 'idle';
      return;
    }
    if (!client || client.connectionState !== 'connected') {
      // onConnected subscribes once the connection is (re)established.
      streamStatus.value = 'waitingForConnection';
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
        if (error instanceof MoavConnectionError) {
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
    latest.value = observation;
    updates.value++;
  }

  function onStreamError(handle: SignalSubscription, error: Error): void {
    if (active?.handle === handle) {
      active = undefined;
    }
    if (error instanceof MoavDeliveryGapError) {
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
    snapshotState,
    updates,
    linkStatus,
    sources,
    entities,
    signals,
    selectedSignal,
    streamSignal,
    entityRequired,
    selectedStream,
    start,
    stop,
    loadCatalog,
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
