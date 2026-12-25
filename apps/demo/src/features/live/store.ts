import { MoavConnectionError, MoavDeliveryGapError, sameStream, streamKeyToString } from '@moav/client';
import type {
  CatalogManifest,
  CommunicationClient,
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
} from '../../catalog';
import type { Selection } from '../../catalog';
import { describeError, formatValue } from '../../format';
import { useSessionStore } from '../../stores/session';
import type { StartOptions } from '../../stores/session';

/** State of the live stream panel: the SDK handle state, plus states owned by the application. */
export type StreamStatus =
  'idle' | 'waitingForConnection' | 'waitingForCatalog' | 'resubscribing' | 'failed' | SubscriptionState;

/** How many times a delivery gap triggers a new subscription before the stream is reported as failed. */
export const GAP_RESUBSCRIBE_LIMIT = 1;

interface ActiveSubscription {
  readonly epoch: number;
  readonly key: StreamKey;
  readonly abort: AbortController;
  handle?: SignalSubscription;
}

/** Selection and live stream state of the single-signal view, on top of the shared session. */
export const useMoavStore = defineStore('live', () => {
  const session = useSessionStore();
  // Not reactive: handles are owned here and never exposed to templates.
  let active: ActiveSubscription | undefined;
  let desired: StreamKey | undefined;
  let epoch = 0;
  let gapResubscribes = 0;
  /** True once the view released the stream; a resumed client then subscribes nothing. */
  let released = false;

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

  const baseUrl = computed(() => session.baseUrl);
  const connectionState = computed(() => session.connectionState);
  const connectionError = computed(() => session.connectionError);
  const catalog = computed(() => session.catalog);
  const catalogError = computed(() => session.catalogError);
  const linkStatus = computed(() => session.linkStatus);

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

  // ---- Catalog and lifecycle ----------------------------------------------------------------------------------------

  /**
   * Applies a catalog. Auto-selection happens only on the first load. A wanted stream that the catalog no longer has is
   * released here, synchronously, before the view's selection watcher runs, so nothing can replace it with another
   * stream; the user has to pick again.
   */
  function applyCatalog(manifest: CatalogManifest, previous: CatalogManifest | null): void {
    const before = selection.value;
    // The exact stream the user chose: the wanted stream, or the key the selection resolved to under the old catalog.
    const chosen = desired ?? (previous ? resolveStream(previous, before) : undefined);
    const retained = accepted.value?.descriptor;
    if (
      stale.value &&
      retained &&
      (retained.unit !== streamSignal.value?.unit || retained.valueType !== streamSignal.value?.valueType)
    ) {
      clearData();
    }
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

  /** Releases the subscription before the client is disposed, and clears the panel afterwards. */
  async function onStopping(): Promise<() => void> {
    const mine = ++epoch;
    desired = undefined;
    await release();
    return () => {
      if (mine === epoch) {
        // Only when no stream was requested during the teardown (that request now waits for the next client).
        stream.value = null;
        streamStatus.value = 'idle';
        clearData();
      }
    };
  }

  session.extend({
    onCatalog: applyCatalog,
    onReady: resumeStream,
    onStopping,
    onResume: () => {
      const key = selectedStream.value;
      if (key && !released) {
        watchStream(key);
      }
    },
  });
  if (session.catalog) {
    applyCatalog(session.catalog, null);
  }

  function start(options: StartOptions): Promise<void> {
    return session.start(options);
  }

  function resume(options?: StartOptions): Promise<void> {
    return session.resume(options);
  }

  function stop(): Promise<void> {
    return session.stop();
  }

  function loadCatalog(): Promise<boolean> {
    return session.loadCatalog();
  }

  function retryCatalog(): Promise<void> {
    return session.retryCatalog();
  }

  function connect(): Promise<void> {
    return session.connect();
  }

  function reconnect(): Promise<void> {
    return session.reconnect();
  }

  /**
   * Subscribes the wanted stream again if it has no subscription, the connection is up and the catalog is current.
   * Decides from the state at call time, never from the outcome of an earlier request.
   */
  function resumeStream(): void {
    const client = session.client();
    if (!client || client.connectionState !== 'connected' || !desired || active) {
      return;
    }
    if (!session.catalogCurrent || !catalog.value) {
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
    released = key === null;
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
    const client = session.client();
    if (!client || client.connectionState !== 'connected' || !session.catalogCurrent) {
      // The session's onReady subscribes once the connection is up and the catalog revalidated.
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
          session.refreshConnectionState();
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
      session.refreshConnectionState();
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
    selectSource,
    selectEntity,
    selectSignal,
    watchStream,
    retryStream,
  };
});
