// A CommunicationClient double with signal and report handles, as far as the live store uses them.
import type {
  CatalogManifest,
  ConnectionState,
  ReportObservation,
  SignalObservation,
  SubscriptionCloseInfo,
  SubscriptionState,
} from '@moav/client';
import { vi } from 'vitest';
import { CATALOG } from '../../catalog-fixture';

interface Options {
  readonly streams: readonly object[];
  readonly recovery?: unknown;
  readonly delivery?: string;
  readonly includeSnapshot?: boolean;
}

export class FakeHandle {
  state: SubscriptionState = 'live';
  recoveries = 0;
  recoveryError: Error | undefined;
  discontinuities = 0;
  readonly ack = { gatewaySessionId: 'session-1', effective: { delivery: 'everyObservation' } };
  private callback: ((batch: { observations: unknown[]; recovered?: boolean }) => void) | undefined;
  snapshot!: Promise<unknown[]>;
  resolveSnapshot!: (states: unknown[]) => void;
  readonly closed: Promise<SubscriptionCloseInfo>;
  private resolveClosed!: (info: SubscriptionCloseInfo) => void;
  ended = false;

  constructor(
    readonly options: Options,
    readonly reports: boolean,
  ) {
    this.newSnapshot();
    this.closed = new Promise((resolve) => (this.resolveClosed = resolve));
  }

  newSnapshot(): void {
    this.snapshot = new Promise((resolve) => (this.resolveSnapshot = resolve));
  }

  onBatch(callback: FakeHandle['callback']): () => void {
    this.callback = callback;
    return () => (this.callback = undefined);
  }

  emit(observations: (SignalObservation | ReportObservation)[], recovered = false): void {
    this.callback?.({ observations, recovered });
  }

  end(info: SubscriptionCloseInfo): void {
    this.ended = true;
    this.state = info.state;
    this.resolveClosed(info);
  }

  readonly unsubscribe = vi.fn(async () => this.end({ state: 'closed' }));
}

export class FakeClient {
  static instances: FakeClient[] = [];
  static catalog: CatalogManifest = CATALOG;
  private state: ConnectionState = 'disconnected';
  private readonly listeners = new Set<(state: ConnectionState) => void>();
  catalog: CatalogManifest = FakeClient.catalog;
  readonly handles: FakeHandle[] = [];
  /** Errors thrown by the next subscribe calls, one per call. */
  readonly subscribeErrors: Error[] = [];

  constructor() {
    FakeClient.instances.push(this);
  }

  get connectionState(): ConnectionState {
    return this.state;
  }

  move(state: ConnectionState): void {
    if (state === this.state) return;
    this.state = state;
    for (const listener of this.listeners) {
      void Promise.resolve().then(() => listener(state));
    }
  }

  onConnectionStateChange(listener: (state: ConnectionState) => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  /** Like the SDK: live signal and report handles plus the health subscription. */
  get activeSubscriptionCount(): number {
    return this.handles.filter((h) => !h.ended).length + (this.state === 'disposed' ? 0 : 1);
  }

  private subscribe(options: Options, reports: boolean): Promise<FakeHandle> {
    const error = this.subscribeErrors.shift();
    if (error) return Promise.reject(error);
    const handle = new FakeHandle(options, reports);
    this.handles.push(handle);
    return Promise.resolve(handle);
  }

  readonly subscribeSignals = vi.fn((options: Options) => this.subscribe(options, false));
  readonly subscribeReports = vi.fn((options: Options) => this.subscribe(options, true));
  readonly getCatalog = vi.fn(async () => this.catalog);
  readonly connect = vi.fn(async () => this.move('connected'));
  readonly dispose = vi.fn(async () => this.move('disposed'));
  readonly subscribeHealth = vi.fn(async () => ({ state: 'live', closed: new Promise<never>(() => undefined) }));
}
