// A CommunicationClient double with operations, requests and one request watch.
import type {
  CatalogManifest,
  ConnectionState,
  OperationDescriptor,
  RequestDetail,
  RequestEvent,
  RequestStatus,
  SubmitRequest,
} from '@moav/client';
import { vi } from 'vitest';
import { CATALOG } from '../../catalog-fixture';

export const INPUT_SCHEMA = {
  type: 'object',
  additionalProperties: false,
  required: ['amount', 'label'],
  properties: {
    amount: { type: 'integer', minimum: 1, maximum: 9 },
    label: { type: 'string', default: 'x', maxLength: 4 },
  },
};

export function operation(extra: Partial<OperationDescriptor> = {}): OperationDescriptor {
  return {
    providerId: 'p.one',
    id: 'op.work',
    version: 2,
    description: 'Invented work.',
    category: 'test',
    capabilities: ['work'],
    inputSchema: { schemaId: 'in', version: 1 },
    outputSchema: { schemaId: 'out', version: 1 },
    target: { requirement: 'none', entityTypes: [] },
    timeout: { minimumMs: 100, defaultMs: 1000, maximumMs: 5000 },
    supportsProgress: true,
    cancellable: true,
    ...extra,
  };
}

export function detail(
  requestId: string,
  status: RequestStatus,
  revision: number,
  extra: Record<string, unknown> = {},
): RequestDetail {
  const terminal = !['accepted', 'running', 'cancellationRequested'].includes(status);
  return {
    requestId,
    providerId: 'p.one',
    operationId: 'op.work',
    operationVersion: 2,
    status,
    revision: String(revision),
    acceptedAt: '2026-03-01T12:00:00Z',
    deadline: '2026-03-01T12:00:30Z',
    updatedAt: '2026-03-01T12:00:00Z',
    input: {},
    ...(terminal ? { outcome: { completedAt: '2026-03-01T12:00:01Z', effectUncertain: false } } : {}),
    ...extra,
  } as RequestDetail;
}

export class FakeWatch {
  state: 'live' | 'faulted' | 'closed' = 'live';
  error: unknown;
  readonly dispose = vi.fn(async () => {
    this.state = 'closed';
  });

  constructor(
    readonly filter: unknown,
    readonly emit: (value: RequestDetail) => void,
  ) {}
}

export class FakeClient {
  static instances: FakeClient[] = [];
  static operations: OperationDescriptor[] = [];
  static schema: unknown = INPUT_SCHEMA;

  private state: ConnectionState = 'disconnected';
  private readonly listeners = new Set<(state: ConnectionState) => void>();
  readonly watches: FakeWatch[] = [];
  readonly submitted: SubmitRequest[] = [];
  readonly details = new Map<string, RequestDetail>();
  events: RequestEvent[] = [];
  /** Errors the next submissions fail with. */
  failures: unknown[] = [];

  constructor() {
    FakeClient.instances.push(this);
  }

  get connectionState(): ConnectionState {
    return this.state;
  }

  move(state: ConnectionState): void {
    this.state = state;
    for (const listener of this.listeners) listener(state);
  }

  onConnectionStateChange(listener: (state: ConnectionState) => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  readonly getCatalog = vi.fn(async (): Promise<CatalogManifest> => CATALOG);
  readonly connect = vi.fn(async () => this.move('connected'));
  readonly dispose = vi.fn(async () => this.move('disposed'));
  readonly subscribeHealth = vi.fn(async () => ({ state: 'live' }));
  readonly getOperations = vi.fn(async () => ({ items: FakeClient.operations, hasMore: false }));
  readonly getSchema = vi.fn(async () => ({ schemaId: 'in', version: 1, schema: FakeClient.schema }));
  readonly submit = vi.fn(async (body: SubmitRequest) => {
    this.submitted.push(body);
    const failure = this.failures.shift();
    if (failure) throw failure;
    const requestId = `r${this.submitted.length}`;
    return { accepted: { requestId, status: 'accepted', revision: '1', replayed: false }, dispose: vi.fn() };
  });
  readonly getRequest = vi.fn(async (id: string) => this.details.get(id) ?? detail(id, 'accepted', 1));
  readonly cancelRequest = vi.fn(async (id: string) => detail(id, 'cancellationRequested', 5));
  readonly getRequestEvents = vi.fn(async () => ({ items: this.events, hasMore: false }));
  readonly watchRequests = vi.fn(async (filter: unknown, callback: (value: RequestDetail) => void) => {
    const watch = new FakeWatch(filter, callback);
    this.watches.push(watch);
    return watch;
  });
}
