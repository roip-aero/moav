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
import { CONNECTION_POLL_MS, linkStatusOf, useMoavStore } from '../src/stores/moav';
import { CATALOG, observation } from './catalog-fixture';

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
    connectionState: ConnectionState = 'disconnected';
    catalog: CatalogManifest | undefined = FakeClient.catalog;
    readonly handles: FakeHandle[] = [];
    subscribeError: Error | undefined;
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
        throw failure;
      }
      this.connectionState = 'connected';
    });
    readonly subscribeSignals = vi.fn(async (options: SubscribeSignalsOptions) => {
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
    expect(store.catalog?.revision).toBe('test-r1');
    expect(store.linkStatus).toBe('connected');
    await store.start({ baseUrl: 'http://other.test' });
    expect(fakes.FakeClient.instances).toHaveLength(1);
  });

  it('exposes discovered options and resolves the selected stream', async () => {
    const { store } = await started();
    expect(store.sources.map((o) => o.value)).toEqual(['p.one', 'p.two']);
    store.selectSource('p.one');
    expect(store.signals.map((o) => o.title)).toEqual(['Depth (m)', 'Ratio', 'Counter (events)']);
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
    await vi.advanceTimersByTimeAsync(CONNECTION_POLL_MS);
    await settle();
    expect(store.linkStatus).toBe('connected');
    expect(client.subscribeSignals).toHaveBeenCalledTimes(2);
    expect(client.getCatalog).toHaveBeenCalledTimes(2);
  });

  it('notices a lost connection by polling when nothing is subscribed', async () => {
    const { store, client } = await started();
    client.connectionState = 'disconnected';
    expect(store.linkStatus).toBe('connected');
    await vi.advanceTimersByTimeAsync(CONNECTION_POLL_MS);
    expect(store.linkStatus).toBe('disconnected');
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

  it('maps SDK connection states to the displayed status', () => {
    expect(linkStatusOf('connecting')).toBe('connecting');
    expect(linkStatusOf('connected')).toBe('connected');
    expect(linkStatusOf('reconnecting')).toBe('interrupted');
    expect(linkStatusOf('disconnected')).toBe('disconnected');
    expect(linkStatusOf('disposed')).toBe('disconnected');
  });
});
