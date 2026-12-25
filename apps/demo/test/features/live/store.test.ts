import { MoavConnectionError, MoavDeliveryGapError, MoavSubscriptionError } from '@moav/client';
import type {
  CatalogManifest,
  ConnectionState,
  CurrentSignalState,
  SignalBatch,
  SignalObservation,
  StreamKey,
  SubscribeSignalsOptions,
  SubscriptionCloseInfo,
  SubscriptionState,
} from '@moav/client';
import type * as Sdk from '@moav/client';
import { createPinia, setActivePinia } from 'pinia';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { effectScope } from 'vue';
import { followSelectedStream } from '../../../src/features/live/followSelectedStream';
import { useMoavStore } from '../../../src/features/live/store';
import { installPageLifecycle } from '../../../src/lifecycle';
import { linkStatusOf } from '../../../src/stores/session';
import { CATALOG, observation } from '../../catalog-fixture';

// The SDK is mocked at the module boundary: only CommunicationClient is replaced; error classes and helpers are real.
const fakes = vi.hoisted(() => {
  class FakeHandle {
    state: SubscriptionState = 'live';
    readonly subscriptionId: string;
    readonly batchCallbacks = new Set<(batch: SignalBatch) => void>();
    readonly errorCallbacks = new Set<(error: Error) => void>();
    readonly snapshot: Promise<readonly CurrentSignalState[]>;
    readonly closed: Promise<SubscriptionCloseInfo>;
    resolveSnapshot!: (states: readonly CurrentSignalState[]) => void;
    resolveClosed!: (info: SubscriptionCloseInfo) => void;
    sequence = 0;
    readonly unsubscribe = vi.fn(async () => {
      this.end({ state: 'closed' });
    });

    constructor(readonly options: SubscribeSignalsOptions) {
      this.subscriptionId = `sub-${String(FakeHandle.count++)}`;
      this.snapshot = new Promise((resolve) => (this.resolveSnapshot = resolve));
      this.closed = new Promise((resolve) => (this.resolveClosed = resolve));
    }

    static count = 1;

    onBatch(callback: (batch: SignalBatch) => void): () => void {
      this.batchCallbacks.add(callback);
      return () => this.batchCallbacks.delete(callback);
    }

    onError(callback: (error: Error) => void): () => void {
      this.errorCallbacks.add(callback);
      return () => this.errorCallbacks.delete(callback);
    }

    emit(observations: readonly SignalObservation[]): void {
      const batch: SignalBatch = {
        gatewaySessionId: 'session-1',
        generation: '1',
        subscriptionId: this.subscriptionId,
        subscriptionRevision: 1,
        batchSequence: String(++this.sequence),
        observations,
      };
      for (const callback of this.batchCallbacks) {
        callback(batch);
      }
    }

    fail(state: 'interrupted' | 'faulted', error: Error): void {
      this.state = state;
      for (const callback of this.errorCallbacks) {
        callback(error);
      }
      this.end({ state, error });
    }

    end(info: SubscriptionCloseInfo): void {
      if (this.state === 'live' || this.state === 'pending') {
        this.state = info.state;
      }
      this.resolveClosed(info);
    }

    dispose(): Promise<void> {
      return this.unsubscribe();
    }
  }

  class FakeClient {
    static instances: FakeClient[] = [];
    static catalog: CatalogManifest | undefined;
    /** Makes the next connect() fail with this error. */
    static connectFailure: Error | undefined;
    /** When set, a failing connect() waits for this promise before it rejects. */
    static connectFailureDelay: Promise<void> | undefined;
    private state: ConnectionState = 'disconnected';
    readonly listeners = new Set<(state: ConnectionState) => void>();

    get connectionState(): ConnectionState {
      return this.state;
    }

    set connectionState(state: ConnectionState) {
      if (state !== this.state) {
        this.state = state;
        for (const listener of this.listeners) {
          void Promise.resolve().then(() => {
            if (this.listeners.has(listener)) listener(state);
          });
        }
      }
    }

    onConnectionStateChange(listener: (state: ConnectionState) => void): () => void {
      this.listeners.add(listener);
      return () => this.listeners.delete(listener);
    }
    catalog: CatalogManifest | undefined = FakeClient.catalog;
    readonly handles: FakeHandle[] = [];
    subscribeError: Error | undefined;
    /** Errors thrown by the next subscribeSignals() calls, one per call. */
    readonly subscribeErrorsOnce: Error[] = [];
    readonly getCatalog = vi.fn(async () => {
      if (!this.catalog) {
        throw new Error('catalog not set');
      }
      return this.catalog;
    });
    readonly connect = vi.fn(async () => {
      const failure = FakeClient.connectFailure;
      if (failure) {
        FakeClient.connectFailure = undefined;
        await FakeClient.connectFailureDelay;
        this.connectionState = 'disconnected';
        throw failure;
      }
      this.connectionState = 'connected';
    });
    readonly subscribeSignals = vi.fn(async (options: SubscribeSignalsOptions) => {
      const once = this.subscribeErrorsOnce.shift();
      if (once) {
        throw once;
      }
      if (this.subscribeError) {
        throw this.subscribeError;
      }
      const handle = new FakeHandle(options);
      this.handles.push(handle);
      return handle;
    });
    readonly dispose = vi.fn(async () => {
      this.connectionState = 'disposed';
    });
    readonly subscribeHealth = vi.fn(async () => ({ state: 'live' }));

    constructor(readonly options: { baseUrl: string; applicationId?: string }) {
      FakeClient.instances.push(this);
    }
  }

  return { FakeClient, FakeHandle };
});

vi.mock('@moav/client', async (importOriginal) => ({
  ...(await importOriginal<typeof Sdk>()),
  CommunicationClient: fakes.FakeClient,
}));

type FakeClient = InstanceType<typeof fakes.FakeClient>;

const DEPTH_E1: StreamKey = { providerId: 'p.one', entityId: 'e1', signalId: 'depth' };
const DEPTH_E2: StreamKey = { providerId: 'p.one', entityId: 'e2', signalId: 'depth' };
const GAP = {
  gatewaySessionId: 'session-1',
  generation: '1',
  subscriptionId: 'x',
  subscriptionRevision: 1,
  afterBatchSequence: '0',
  lost: '3',
  reason: 'queueOverflow',
  closed: true,
};

/** Lets pending promise callbacks run. */
async function settle(): Promise<void> {
  for (let i = 0; i < 10; i++) {
    await Promise.resolve();
  }
}

async function started(): Promise<{ store: ReturnType<typeof useMoavStore>; client: FakeClient }> {
  const store = useMoavStore();
  const pending = store.start({ baseUrl: 'http://gateway.test' });
  const client = fakes.FakeClient.instances.at(-1);
  if (!client) {
    throw new Error('no client created');
  }
  await pending;
  await settle();
  return { store, client };
}

function lastHandle(client: FakeClient): InstanceType<typeof fakes.FakeHandle> {
  const handle = client.handles.at(-1);
  if (!handle) {
    throw new Error('no subscription');
  }
  return handle;
}

describe('moav store', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    setActivePinia(createPinia());
    fakes.FakeClient.instances.length = 0;
    fakes.FakeClient.catalog = CATALOG;
    fakes.FakeClient.connectFailureDelay = undefined;
  });

  afterEach(async () => {
    await useMoavStore().stop();
    vi.useRealTimers();
  });

  it('creates one client from the configured base URL, loads the catalog and connects', async () => {
    const { store, client } = await started();
    expect(fakes.FakeClient.instances).toHaveLength(1);
    expect(client.options).toEqual({ baseUrl: 'http://gateway.test', applicationId: 'moav-demo' });
    expect(client.connect).toHaveBeenCalledTimes(1);
    // The start-up load ran before the connection existed, so the store revalidated once connected.
    expect(client.getCatalog).toHaveBeenCalledTimes(2);
    expect(store.catalog?.revision).toBe('test-r1');
    expect(store.linkStatus).toBe('connected');
    await store.start({ baseUrl: 'http://other.test' });
    expect(fakes.FakeClient.instances).toHaveLength(1);
  });

  it('exposes discovered options and resolves the selected stream', async () => {
    const { store } = await started();
    expect(store.sources.map((o) => o.value)).toEqual(['p.one', 'p.two']);
    store.selectSource('p.one');
    expect(store.signals.map((o) => o.title)).toEqual([
      'Depth (m)',
      'Ratio',
      'Counter (events)',
      'Small',
      'Price (credits)',
    ]);
    store.selectSignal('depth');
    expect(store.selectedStream).toBeNull();
    store.selectEntity('e1');
    expect(store.selectedStream).toEqual(DEPTH_E1);
    store.selectSource('p.two');
    expect(store.selection).toEqual({ providerId: 'p.two', entityId: null, signalId: null });
  });

  it('subscribes with a snapshot and shows the latest observation of the selected stream only', async () => {
    const { store, client } = await started();
    store.watchStream(DEPTH_E1);
    await settle();
    const handle = lastHandle(client);
    expect(handle.options).toMatchObject({ streams: [DEPTH_E1], includeSnapshot: true });

    const snapshotLatest = observation(DEPTH_E1, '3');
    handle.resolveSnapshot([
      { ...DEPTH_E1, latest: snapshotLatest, freshness: 'fresh', evaluatedAt: '2026-01-01T00:00:00Z' },
    ]);
    await settle();
    expect(store.latest).toEqual(snapshotLatest);
    expect(store.snapshotState?.freshness).toBe('fresh');

    handle.emit([observation(DEPTH_E1, '4'), observation(DEPTH_E2, '5')]);
    expect(store.latest?.ingestionSequence).toBe('4');
    expect(store.latest?.sourceTimestamp).toBe('2026-01-01T00:00:04.1234567Z');
    // An older observation never replaces a newer one.
    handle.emit([observation(DEPTH_E1, '2')]);
    expect(store.latest?.ingestionSequence).toBe('4');
    expect(store.updates).toBe(2);
    expect(store.streamStatus).toBe('live');
  });

  it('releases the subscription when the selection changes and when the view goes away', async () => {
    const { store, client } = await started();
    store.watchStream(DEPTH_E1);
    await settle();
    const first = lastHandle(client);
    store.watchStream({ ...DEPTH_E1 });
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);

    store.watchStream(DEPTH_E2);
    await settle();
    expect(first.unsubscribe).toHaveBeenCalled();
    const second = lastHandle(client);
    expect(second).not.toBe(first);
    expect(second.options.streams).toEqual([DEPTH_E2]);
    // Late batches of the released handle are ignored.
    first.emit([observation(DEPTH_E1, '9')]);
    expect(store.latest).toBeNull();

    store.watchStream(null);
    await settle();
    expect(second.unsubscribe).toHaveBeenCalled();
    expect(store.stream).toBeNull();
    expect(store.streamStatus).toBe('idle');
  });

  it('resubscribes once after a delivery gap, then reports a repeated gap as an error', async () => {
    const { store, client } = await started();
    store.watchStream(DEPTH_E1);
    await settle();
    const gap = {
      gatewaySessionId: 'session-1',
      generation: '1',
      subscriptionId: 'x',
      subscriptionRevision: 1,
      afterBatchSequence: '4',
      lost: '7',
      reason: 'queueOverflow',
      closed: true,
    };
    lastHandle(client).fail('faulted', new MoavDeliveryGapError(gap));
    expect(store.notice).toMatch(/delivery gap.*resubscribing/i);
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(store.notice).toMatch(/resubscribed$/);

    lastHandle(client).fail('faulted', new MoavDeliveryGapError(gap));
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(store.streamStatus).toBe('failed');
    expect(store.streamError).toMatch(/again/);

    store.retryStream();
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(3);
    expect(store.streamError).toBeNull();
  });

  it('shows other subscription failures', async () => {
    const { store, client } = await started();
    client.subscribeError = new MoavSubscriptionError('INVALID_REQUEST', 'rejected', 'sub-x', [
      { stream: DEPTH_E1, code: 'UNKNOWN_STREAM', detail: 'no such stream' },
    ]);
    store.watchStream(DEPTH_E1);
    await settle();
    expect(store.streamStatus).toBe('failed');
    expect(store.streamError).toContain('UNKNOWN_STREAM');
  });

  it('shows an interruption at once and subscribes again when the connection is back', async () => {
    const { store, client } = await started();
    store.watchStream(DEPTH_E1);
    await settle();
    client.connectionState = 'reconnecting';
    lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));
    expect(store.linkStatus).toBe('interrupted');
    expect(store.streamStatus).toBe('interrupted');

    client.connectionState = 'connected';
    await settle();
    expect(store.linkStatus).toBe('connected');
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(client.getCatalog).toHaveBeenCalledTimes(3);
  });

  it('revalidates after a disconnect and reconnect in the same turn', async () => {
    const { client } = await started();
    client.getCatalog.mockClear();
    client.connectionState = 'reconnecting';
    client.connectionState = 'connected';
    await settle();
    expect(client.getCatalog).toHaveBeenCalledOnce();
  });

  it('notices a lost connection immediately when nothing is subscribed', async () => {
    const { store, client } = await started();
    expect(vi.getTimerCount()).toBe(0);
    client.connectionState = 'disconnected';
    await Promise.resolve();
    expect(store.linkStatus).toBe('disconnected');
    await store.stop();
    expect(client.listeners.size).toBe(0);
  });

  it('waits for the connection before subscribing', async () => {
    fakes.FakeClient.connectFailure = new MoavConnectionError('gateway unreachable');
    const store = useMoavStore();
    const pending = store.start({ baseUrl: 'http://gateway.test' });
    const client = fakes.FakeClient.instances.at(-1) as FakeClient;
    await pending;
    expect(store.connectionError).toBe('gateway unreachable');
    expect(store.linkStatus).toBe('disconnected');
    store.watchStream(DEPTH_E1);
    await settle();
    expect(store.streamStatus).toBe('waitingForConnection');
    expect(client.subscribeSignals).not.toHaveBeenCalled();

    await store.reconnect();
    await settle();
    expect(store.linkStatus).toBe('connected');
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
  });

  it('disposes the client on stop', async () => {
    const { store, client } = await started();
    store.watchStream(DEPTH_E1);
    await settle();
    const handle = lastHandle(client);
    await store.stop();
    expect(handle.unsubscribe).toHaveBeenCalled();
    expect(client.dispose).toHaveBeenCalled();
    expect(store.linkStatus).toBe('disconnected');
  });

  it('never shows the previous session as live after a reconnect with an empty snapshot', async () => {
    const { store, client } = await started();
    store.watchStream(DEPTH_E1);
    await settle();
    lastHandle(client).resolveSnapshot([]);
    lastHandle(client).emit([observation(DEPTH_E1, '7')]);
    expect(store.latest?.ingestionSequence).toBe('7');
    expect(store.stale).toBe(false);

    client.connectionState = 'reconnecting';
    lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));
    // The last value stays visible, marked stale, while the connection is down.
    expect(store.latest?.ingestionSequence).toBe('7');
    expect(store.stale).toBe(true);

    // The gateway restarted: a new session whose snapshot has no state for the stream yet.
    client.connectionState = 'connected';
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(store.latest).toBeNull();
    expect(store.stale).toBe(false);
    lastHandle(client).resolveSnapshot([]);
    await settle();
    expect(store.latest).toBeNull();
    expect(store.snapshotState).toBeNull();
    expect(store.updates).toBe(0);
    expect(store.streamStatus).toBe('live');

    lastHandle(client).emit([observation(DEPTH_E1, '1', { gatewaySessionId: 'session-2' })]);
    expect(store.latest?.gatewaySessionId).toBe('session-2');
  });

  it.each([{ unit: 'ft' }, { valueType: 'float64' }] as const)(
    'clears stale depth when a disconnected catalog retry changes %o',
    async (change) => {
      const { store, client } = await started();
      store.watchStream(DEPTH_E1);
      await settle();
      lastHandle(client).emit([observation(DEPTH_E1, '5')]);
      expect(store.displayedValue).toBe('5 m');

      client.connectionState = 'disconnected';
      lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));
      expect(store.stale).toBe(true);
      expect(store.displayedValue).toBe('5 m');

      client.catalog = {
        ...CATALOG,
        revision: 'test-r2',
        signals: CATALOG.signals.map((s) => (s.id === 'depth' ? { ...s, ...change } : s)),
      };
      await store.retryCatalog();
      expect(store.streamSignal).toMatchObject(change);
      expect(store.displayedValue).toBeNull();
      expect(store.latest).toBeNull();
    },
  );

  it('shows changed descriptor metadata after the catalog is revalidated on reconnect', async () => {
    const { store, client } = await started();
    store.selectSource('p.one');
    expect(store.signals.find((o) => o.value === 'depth')?.title).toBe('Depth (m)');
    client.catalog = {
      ...CATALOG,
      revision: 'test-r2',
      signals: CATALOG.signals.map((s) => (s.id === 'depth' ? { ...s, displayName: 'Water depth', unit: 'ft' } : s)),
    };
    client.connectionState = 'reconnecting';
    client.connectionState = 'connected';
    await settle();
    expect(store.catalog?.revision).toBe('test-r2');
    expect(store.signals.find((o) => o.value === 'depth')?.title).toBe('Water depth (ft)');
  });

  it('restarts the client and the selected subscription when the page is restored from the bfcache', async () => {
    const { store, client } = await started();
    store.selectSource('p.one');
    store.selectEntity('e1');
    store.selectSignal('depth');
    store.watchStream(store.selectedStream);
    await settle();
    const first = lastHandle(client);

    const page = new EventTarget();
    installPageLifecycle(page, store, { baseUrl: 'http://gateway.test' });
    page.dispatchEvent(new Event('pagehide'));
    // Restored while the teardown is still pending.
    const restored = Object.assign(new Event('pageshow'), { persisted: true });
    page.dispatchEvent(restored);
    await settle();
    await settle();

    expect(first.unsubscribe).toHaveBeenCalled();
    expect(client.dispose).toHaveBeenCalled();
    expect(fakes.FakeClient.instances).toHaveLength(2);
    const second = fakes.FakeClient.instances[1] as FakeClient;
    expect(second.connect).toHaveBeenCalledTimes(1);
    expect(store.linkStatus).toBe('connected');
    expect(lastHandle(second).options.streams).toEqual([DEPTH_E1]);
    expect(store.stream).toEqual(DEPTH_E1);

    // A pageshow that is not a bfcache restore does nothing.
    page.dispatchEvent(new Event('pageshow'));
    await settle();
    expect(fakes.FakeClient.instances).toHaveLength(2);
  });

  it('keeps Reconnect usable after the client was stopped', async () => {
    const { store } = await started();
    await store.stop();
    expect(store.linkStatus).toBe('disconnected');
    expect(store.baseUrl).toBe('http://gateway.test');
    await store.reconnect();
    await settle();
    expect(fakes.FakeClient.instances).toHaveLength(2);
    expect(store.linkStatus).toBe('connected');
  });

  it('revalidates the catalog before subscribing again after a reconnect', async () => {
    const { store, client } = await started();
    store.watchStream(DEPTH_E1);
    await settle();
    client.connectionState = 'reconnecting';
    lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));

    let resolveCatalog!: (catalog: CatalogManifest) => void;
    client.getCatalog.mockImplementationOnce(() => new Promise((resolve) => (resolveCatalog = resolve)));
    client.connectionState = 'connected';
    await settle();
    // Connected again, but no subscription until the catalog revalidation has finished.
    expect(store.linkStatus).toBe('connected');
    expect(client.getCatalog).toHaveBeenCalledTimes(3);
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
    // A selection or retry in the meantime does not bypass the revalidation either.
    store.retryStream();
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
    expect(store.streamStatus).toBe('waitingForCatalog');

    resolveCatalog({
      ...CATALOG,
      revision: 'test-r2',
      signals: CATALOG.signals.map((s) => (s.id === 'depth' ? { ...s, unit: 'ft' } : s)),
    });
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(store.catalog?.revision).toBe('test-r2');
    expect(store.streamSignal?.unit).toBe('ft');
  });

  it('does not resubscribe when the catalog revalidation fails, and shows the error with Retry', async () => {
    const { store, client } = await started();
    store.watchStream(DEPTH_E1);
    await settle();
    lastHandle(client).emit([observation(DEPTH_E1, '4')]);
    client.connectionState = 'reconnecting';
    lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));

    client.getCatalog.mockRejectedValueOnce(new Error('catalog unavailable'));
    client.connectionState = 'connected';
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
    expect(store.catalogError).toBe('catalog unavailable');
    expect(store.streamStatus).toBe('waitingForCatalog');
    expect(store.stale).toBe(true);

    await store.retryCatalog();
    await settle();
    expect(store.catalogError).toBeNull();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(store.latest).toBeNull();
  });

  it('drops the stream instead of resubscribing when the revalidated catalog no longer has it', async () => {
    const { store, client } = await started();
    store.selectSource('p.one');
    store.selectEntity('e1');
    store.selectSignal('depth');
    store.watchStream(DEPTH_E1);
    await settle();
    client.connectionState = 'reconnecting';
    lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));
    client.catalog = { ...CATALOG, signals: CATALOG.signals.filter((s) => s.id !== 'depth') };
    client.connectionState = 'connected';
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
    expect(store.selection.signalId).toBeNull();
    expect(store.stream).toBeNull();
    expect(store.notice).toMatch(/no longer/);
  });

  it('ignores an older catalog request that resolves after a newer one', async () => {
    const { store, client } = await started();
    store.watchStream(DEPTH_E1);
    await settle();
    const deferred: { resolve: (c: CatalogManifest) => void; reject: (e: Error) => void }[] = [];
    client.getCatalog.mockImplementation(
      () => new Promise<CatalogManifest>((resolve, reject) => deferred.push({ resolve, reject })),
    );

    // Request A starts while connected; the connection then drops and comes back, which starts request B.
    const retry = store.retryCatalog();
    client.connectionState = 'reconnecting';
    lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));
    client.connectionState = 'connected';
    await settle();
    expect(deferred).toHaveLength(2);
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);

    const unitOf = (catalog: CatalogManifest | null): string | undefined =>
      catalog?.signals.find((s) => s.id === 'depth')?.unit;
    const revised = (revision: string, unit: string): CatalogManifest => ({
      ...CATALOG,
      revision,
      signals: CATALOG.signals.map((s) => (s.id === 'depth' ? { ...s, unit } : s)),
    });
    deferred[1]?.resolve(revised('test-new', 'ft'));
    await settle();
    expect(store.catalog?.revision).toBe('test-new');
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);

    // The stale request A answers last: neither its response nor an error may change anything.
    deferred[0]?.resolve(revised('test-old', 'm'));
    await retry;
    await settle();
    expect(store.catalog?.revision).toBe('test-new');
    expect(unitOf(store.catalog)).toBe('ft');
    expect(store.streamSignal?.unit).toBe('ft');
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);

    // Same with a stale failure.
    const retry2 = store.retryCatalog();
    client.connectionState = 'reconnecting';
    client.connectionState = 'connected';
    await settle();
    expect(deferred).toHaveLength(4);
    deferred[3]?.resolve(revised('test-newer', 'yd'));
    await settle();
    deferred[2]?.reject(new Error('stale failure'));
    await retry2;
    await settle();
    expect(store.catalogError).toBeNull();
    expect(store.catalog?.revision).toBe('test-newer');
  });

  it('never switches the watched stream to a replacement when its entity disappears (selection watcher active)', async () => {
    const { store, client } = await started();
    const scope = effectScope();
    scope.run(() => followSelectedStream(store));
    store.selectSource('p.one');
    store.selectEntity('e1');
    store.selectSignal('depth');
    await settle();
    expect(lastHandle(client).options.streams).toEqual([DEPTH_E1]);
    lastHandle(client).emit([observation(DEPTH_E1, '3')]);

    client.connectionState = 'reconnecting';
    lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));
    // e1 is gone; e2 is now the only entity of the source.
    client.catalog = { ...CATALOG, revision: 'test-r2', entities: CATALOG.entities.filter((e) => e.id !== 'e1') };
    client.connectionState = 'connected';
    await settle();

    expect(store.catalog?.revision).toBe('test-r2');
    expect(store.selection).toEqual({ providerId: 'p.one', entityId: null, signalId: null });
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
    expect(store.stream).toBeNull();
    expect(store.latest).toBeNull();
    expect(store.notice).toMatch(/no longer a numeric stream in the catalog/);

    // An explicit new choice subscribes again.
    store.selectEntity('e2');
    store.selectSignal('depth');
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(lastHandle(client).options.streams).toEqual([DEPTH_E2]);

    scope.stop();
    await settle();
    expect(lastHandle(client).unsubscribe).toHaveBeenCalled();
  });

  it('revalidates the catalog after a failed initial connect before it subscribes', async () => {
    let releaseFailure!: () => void;
    fakes.FakeClient.connectFailureDelay = new Promise<void>((resolve) => (releaseFailure = resolve));
    fakes.FakeClient.connectFailure = new MoavConnectionError('hub unavailable');
    const store = useMoavStore();
    const pending = store.start({ baseUrl: 'http://gateway.test' });
    const client = fakes.FakeClient.instances.at(-1) as FakeClient;
    await settle();
    // The catalog arrives first; then the connection attempt fails.
    expect(store.catalog?.revision).toBe('test-r1');
    releaseFailure();
    await pending;
    await settle();
    expect(store.linkStatus).toBe('disconnected');
    expect(store.catalog?.revision).toBe('test-r1');
    store.watchStream(DEPTH_E1);
    await settle();
    expect(store.streamStatus).toBe('waitingForConnection');

    // The gateway comes back with a changed unit.
    client.catalog = {
      ...CATALOG,
      revision: 'test-r2',
      signals: CATALOG.signals.map((s) => (s.id === 'depth' ? { ...s, unit: 'ft' } : s)),
    };
    const catalogCalls = client.getCatalog.mock.calls.length;
    await store.reconnect();
    await settle();
    expect(client.getCatalog).toHaveBeenCalledTimes(catalogCalls + 1);
    expect(store.catalog?.revision).toBe('test-r2');
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
    // Subscribed only after the revalidation request.
    expect(client.subscribeSignals.mock.invocationCallOrder[0]).toBeGreaterThan(
      client.getCatalog.mock.invocationCallOrder[catalogCalls] ?? Infinity,
    );
    lastHandle(client).emit([observation(DEPTH_E1, '5')]);
    expect(store.displayedValue).toBe('5 ft');
  });

  it('requires an explicit choice when a report changes from entity-scoped to unscoped (selection watcher active)', async () => {
    const { store, client } = await started();
    const scope = effectScope();
    scope.run(() => followSelectedStream(store));
    store.selectSource('p.one');
    store.selectEntity('e1');
    store.selectSignal('depth');
    await settle();
    expect(lastHandle(client).options.streams).toEqual([DEPTH_E1]);

    client.connectionState = 'reconnecting';
    lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));
    client.catalog = {
      ...CATALOG,
      revision: 'test-r2',
      reports: CATALOG.reports.map((r) => (r.id === 'p.one.report' ? { ...r, entityScoped: false } : r)),
    };
    client.connectionState = 'connected';
    await settle();

    // The old key (p.one/e1/depth) no longer exists; the unscoped key p.one/depth is never derived automatically.
    expect(store.catalog?.revision).toBe('test-r2');
    expect(store.selection).toEqual({ providerId: 'p.one', entityId: 'e1', signalId: null });
    expect(store.selectedStream).toBeNull();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
    expect(store.stream).toBeNull();
    expect(store.notice).toMatch(/p\.one\/e1\/depth is no longer a numeric stream/);

    store.selectSignal('depth');
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(lastHandle(client).options.streams).toEqual([{ providerId: 'p.one', signalId: 'depth' }]);
    scope.stop();
  });

  it('releases an unscoped stream whose report becomes entity-scoped', async () => {
    const { store, client } = await started();
    const scope = effectScope();
    scope.run(() => followSelectedStream(store));
    store.selectSource('p.two');
    store.selectSignal('speed');
    await settle();
    expect(lastHandle(client).options.streams).toEqual([{ providerId: 'p.two', signalId: 'speed' }]);
    client.connectionState = 'reconnecting';
    lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));
    client.catalog = {
      ...CATALOG,
      entities: [...CATALOG.entities, { providerId: 'p.two', id: 'x1', displayName: 'X1' }],
      reports: CATALOG.reports.map((r) => (r.id === 'p.two.report' ? { ...r, entityScoped: true } : r)),
    };
    client.connectionState = 'connected';
    await settle();
    expect(store.selection).toEqual({ providerId: 'p.two', entityId: null, signalId: null });
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);
    expect(store.notice).toMatch(/no longer a numeric stream/);
    scope.stop();
  });

  it('recovers from a delivery gap that rejects the subscribe call itself', async () => {
    const { store, client } = await started();
    client.subscribeErrorsOnce.push(new MoavDeliveryGapError(GAP));
    store.watchStream(DEPTH_E1);
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(lastHandle(client).options).toMatchObject({ streams: [DEPTH_E1], includeSnapshot: true });
    expect(store.notice).toMatch(/delivery gap.*resubscribed$/i);
    expect(store.streamError).toBeNull();
    expect(store.streamStatus).toBe('live');
  });

  it('reports a repeated gap during subscription as an error with Resubscribe', async () => {
    const { store, client } = await started();
    client.subscribeErrorsOnce.push(new MoavDeliveryGapError(GAP), new MoavDeliveryGapError(GAP));
    store.watchStream(DEPTH_E1);
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(store.streamStatus).toBe('failed');
    expect(store.streamError).toMatch(/again/);

    // A gap on the live handle after a rejected subscribe counts against the same single retry.
    store.retryStream();
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(3);
    expect(store.streamError).toBeNull();
    expect(store.streamStatus).toBe('live');
    client.subscribeErrorsOnce.push(new MoavDeliveryGapError(GAP));
    lastHandle(client).fail('faulted', new MoavDeliveryGapError(GAP));
    await settle();
    expect(client.subscribeSignals).toHaveBeenCalledTimes(4);
    expect(store.streamStatus).toBe('failed');
  });

  it('never treats a catalog retried while reconnecting as current', async () => {
    const { store, client } = await started();
    store.watchStream(DEPTH_E1);
    await settle();
    client.connectionState = 'reconnecting';
    lastHandle(client).fail('interrupted', new MoavConnectionError('interrupted'));

    // Retry while reconnecting: the response is shown, but it may still be the previous gateway session's catalog.
    client.catalog = { ...CATALOG, revision: 'test-old' };
    await store.retryCatalog();
    await settle();
    expect(store.catalog?.revision).toBe('test-old');
    expect(client.subscribeSignals).toHaveBeenCalledTimes(1);

    // The descriptor changes before the reconnect completes.
    client.catalog = {
      ...CATALOG,
      revision: 'test-new',
      signals: CATALOG.signals.map((s) => (s.id === 'depth' ? { ...s, unit: 'ft' } : s)),
    };
    const catalogCalls = client.getCatalog.mock.calls.length;
    client.connectionState = 'connected';
    await settle();
    expect(client.getCatalog).toHaveBeenCalledTimes(catalogCalls + 1);
    expect(store.catalog?.revision).toBe('test-new');
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(client.subscribeSignals.mock.invocationCallOrder[1]).toBeGreaterThan(
      client.getCatalog.mock.invocationCallOrder[catalogCalls] ?? Infinity,
    );
    expect(store.streamSignal?.unit).toBe('ft');
  });

  it('maps SDK connection states to the displayed status', () => {
    expect(linkStatusOf('connecting')).toBe('connecting');
    expect(linkStatusOf('connected')).toBe('connected');
    expect(linkStatusOf('reconnecting')).toBe('interrupted');
    expect(linkStatusOf('disconnected')).toBe('disconnected');
    expect(linkStatusOf('disposed')).toBe('disconnected');
  });
});
