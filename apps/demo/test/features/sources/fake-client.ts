// A CommunicationClient double with the calls the sources store makes. All data is invented.
import type {
  CatalogManifest,
  ConnectionState,
  OriginHealth,
  RequestDetail,
  SubmitRequest,
  SystemDiagnostics,
  SystemHealth,
  SubscriptionCloseInfo,
  SubscriptionState,
} from '@moav/client';
import { vi } from 'vitest';
import { CATALOG } from '../../catalog-fixture';
import { operation } from './operations';

export const SOURCES_CATALOG: CatalogManifest = {
  ...CATALOG,
  operations: [
    operation('p.one', 'one.pause', 'simulation.pause'),
    operation('p.one', 'one.speed', 'simulation.speed'),
    operation('p.one', 'one.scenario', 'simulation.scenario'),
    operation('p.one', 'one.statistics', 'simulation.statistics'),
  ],
};

const SCHEMAS: Record<string, unknown> = {
  'one.pause.input': { type: 'object', properties: {} },
  'one.speed.input': {
    type: 'object',
    required: ['multiplier'],
    properties: { multiplier: { type: 'number', minimum: 0.1, maximum: 100 } },
  },
  'one.scenario.input': {
    type: 'object',
    required: ['scenario'],
    properties: { scenario: { type: 'string', enum: ['calm', 'rough'] } },
  },
  'one.statistics.input': { type: 'object', properties: {} },
};

export function origin(providerId: string, connectivity = 'connected', activity = 'active', second = 0): OriginHealth {
  return { providerId, connectivity, activity, changedAt: `2026-01-01T00:00:0${second}Z` };
}

export class FakeHandle {
  state: SubscriptionState = 'live';
  recoveries = 0;
  recoveryError: Error | undefined;
  discontinuities = 0;
  readonly checkpoint = undefined;
  readonly ack = { gatewaySessionId: 'session-1' };
  private callback: ((batch: { observations: unknown[]; recovered?: boolean }) => void) | undefined;
  readonly snapshot = Promise.resolve([]);
  readonly closed: Promise<SubscriptionCloseInfo>;
  private resolveClosed!: (info: SubscriptionCloseInfo) => void;
  ended = false;

  constructor(readonly options: { readonly streams: readonly object[]; readonly recovery?: unknown }) {
    this.closed = new Promise((resolve) => (this.resolveClosed = resolve));
  }

  onBatch(callback: FakeHandle['callback']): () => void {
    this.callback = callback;
    return () => (this.callback = undefined);
  }

  emit(observations: unknown[], recovered = false): void {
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
  private state: ConnectionState = 'disconnected';
  private readonly listeners = new Set<(state: ConnectionState) => void>();
  readonly handles: FakeHandle[] = [];
  readonly healthListeners: ((health: SystemHealth) => void)[] = [];
  readonly submitted: SubmitRequest[] = [];
  /** Errors thrown by the next submit calls, one per call. */
  readonly submitErrors: Error[] = [];
  /** How a waited request ends; an Error is thrown by `wait`. */
  outcome: Partial<RequestDetail> | Error = { status: 'succeeded' };
  sources: OriginHealth[] = [origin('p.one'), origin('p.two')];
  diagnostics: SystemDiagnostics = {
    gateway: {
      accepted: '40',
      rejected: '2',
      duplicates: '1',
      identityConflicts: '0',
      outOfOrder: '3',
      duplicateWindowEvictions: '0',
    },
    sources: [
      {
        providerId: 'p.one',
        attempted: '50',
        suppressed: '5',
        emitted: '45',
        duplicate: '1',
        delayed: '3',
        malformed: '2',
      },
    ],
  };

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

  readonly getCatalog = vi.fn(async () => SOURCES_CATALOG);
  readonly connect = vi.fn(async () => this.move('connected'));
  readonly dispose = vi.fn(async () => this.move('disposed'));
  readonly subscribeHealth = vi.fn(async (callback: (health: SystemHealth) => void) => {
    this.healthListeners.push(callback);
    return { state: 'live', closed: new Promise<never>(() => undefined) };
  });
  readonly getProviderStatus = vi.fn(async () => ({ sources: this.sources }));
  readonly getSystemDiagnostics = vi.fn(async () => this.diagnostics);
  readonly getSchema = vi.fn(async (schemaId: string) => ({ schemaId, version: 1, schema: SCHEMAS[schemaId] }));
  readonly subscribeSignals = vi.fn(async (options: FakeHandle['options']) => {
    const handle = new FakeHandle(options);
    this.handles.push(handle);
    return handle;
  });
  readonly submit = vi.fn(async (request: SubmitRequest) => {
    const error = this.submitErrors.shift();
    if (error) throw error;
    this.submitted.push(request);
    const requestId = `req-${this.submitted.length}`;
    return {
      requestId,
      accepted: { requestId, status: 'accepted', revision: '1', replayed: false },
      wait: vi.fn(async () => {
        if (this.outcome instanceof Error) throw this.outcome;
        return { requestId, revision: '2', outcome: {}, ...this.outcome };
      }),
      dispose: vi.fn(),
    };
  });
  readonly getRequest = vi.fn(async (requestId: string) => ({
    requestId,
    revision: '2',
    status: 'succeeded',
    outcome: { result: null },
  }));
}

export function lastClient(): FakeClient {
  const client = FakeClient.instances.at(-1);
  if (!client) throw new Error('no client created');
  return client;
}
