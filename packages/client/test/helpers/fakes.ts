import type { FetchLike, HubConnectionFactory, HubConnectionLike } from '../../src/index.js';
import type {
  SignalBatch,
  SignalObservation,
  SnapshotChunk,
  SnapshotComplete,
  SubscriptionAck,
  SystemInfo,
} from '../../src/index.js';

export interface RecordedRequest {
  readonly url: string;
  readonly method: string;
  readonly headers: Record<string, string>;
  readonly body: unknown;
  readonly signal: AbortSignal | undefined;
}

type Responder = (request: RecordedRequest) => Response | Promise<Response>;

/** Fake fetch answering queued responders in order; the last responder repeats when the queue runs dry. */
export class FakeFetch {
  readonly requests: RecordedRequest[] = [];
  readonly #responders: Responder[] = [];

  readonly fetch: FetchLike = async (input, init) => {
    const headers: Record<string, string> = {};
    new Headers(init.headers).forEach((value, key) => {
      headers[key] = value;
    });
    const request: RecordedRequest = {
      url: input,
      method: init.method ?? 'GET',
      headers,
      body: typeof init.body === 'string' ? (JSON.parse(init.body) as unknown) : undefined,
      signal: init.signal ?? undefined,
    };
    this.requests.push(request);
    const responder = this.#responders.length > 1 ? this.#responders.shift() : this.#responders[0];
    if (!responder) {
      throw new Error(`No fake response for ${request.method} ${request.url}`);
    }
    return responder(request);
  };

  respond(...responders: Responder[]): this {
    this.#responders.push(...responders);
    return this;
  }
}

export function json(body: unknown, status = 200, headers: Record<string, string> = {}): Responder {
  return () =>
    new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

export function problem(status: number, extensions: Record<string, unknown>, headers: Record<string, string> = {}) {
  return json({ title: 'Problem', status, ...extensions }, status, {
    'Content-Type': 'application/problem+json',
    ...headers,
  });
}

/** One responder that dispatches on the request path after `/api/v1/` (e.g. `system/info`, `catalog`). */
export function byPath(routes: Record<string, Responder>, fallback: Responder = json({}, 404)): Responder {
  return (request) => {
    const path = new URL(request.url).pathname.replace(/^\/api\/v1\//, '');
    return (routes[path] ?? fallback)(request);
  };
}

/** A minimal compatible catalog declaring the given signals (provider `test.source`, revision `rev-1`). */
export function catalogOf(
  signals: { id: string; valueType: string; enumValues?: string[]; providerId?: string }[],
  apiVersion = '1.0',
  revision = 'rev-1',
): unknown {
  return {
    apiVersion,
    revision,
    adapterInstanceId: 'adapter-1',
    sources: [],
    entities: [],
    reports: [],
    signals: signals.map((s) => ({
      providerId: s.providerId ?? 'test.source',
      id: s.id,
      reportId: 'test.report',
      valuePath: `/${s.id}`,
      valueType: s.valueType,
      displayName: s.id,
      categoryPath: [],
      tags: [],
      ...(s.enumValues ? { enumValues: s.enumValues } : {}),
    })),
  };
}

export function networkError(message = 'fetch failed'): Responder {
  return () => Promise.reject(new TypeError(message));
}

/** Never answers until the request is aborted. */
export function hang(): Responder {
  return (request) =>
    new Promise<Response>((_, reject) => {
      request.signal?.addEventListener('abort', () => reject(request.signal?.reason ?? new Error('aborted')), {
        once: true,
      });
    });
}

export const systemInfo = (apiVersion = '1.0'): SystemInfo => ({
  gatewayVersion: '0.0.0-test',
  apiVersion,
  gatewaySessionId: 'session-1',
  adapterInstanceId: 'adapter-1',
  providerIds: ['test.source'],
  catalogRevision: 'rev-1',
  features: ['signals.current', 'signals.live'],
  limits: { maxSignalStreamsPerConnection: 100, maxBatchItems: 500, maxBatchDelayMs: 50, maxIncomingReportBytes: 1 },
});

type Handler = (...args: never[]) => void;
type InvokeHandler = (hub: FakeHub, method: string, args: unknown[]) => Promise<unknown>;

/** Scriptable stand-in for a SignalR HubConnection. */
export class FakeHub implements HubConnectionLike {
  state = 'Disconnected';
  readonly invocations: { method: string; args: unknown[] }[] = [];
  readonly #handlers = new Map<string, Set<Handler>>();
  #close: ((error?: Error) => void)[] = [];
  #reconnecting: ((error?: Error) => void)[] = [];
  #reconnected: ((id?: string) => void)[] = [];
  stopCount = 0;
  onInvoke: InvokeHandler = (_hub, method) =>
    method === 'Unsubscribe' ? Promise.resolve(true) : Promise.reject(new Error(`unexpected ${method}`));

  /** When set, start() waits for it (simulates a slow negotiate). */
  startGate: Promise<void> | undefined;
  /** When set, start() rejects with it. */
  startError: Error | undefined;
  startCount = 0;
  /** When set, stop() waits for it before stopping (simulates a slow shutdown). */
  stopGate: Promise<void> | undefined;
  /** When set, stop() rejects with it and the state is left unchanged (an unconfirmed shutdown). */
  stopError: Error | undefined;

  async start(): Promise<void> {
    this.startCount++;
    this.state = 'Connecting';
    if (this.startError) {
      this.state = 'Disconnected';
      throw this.startError;
    }
    if (this.startGate) {
      await this.startGate;
    }
    if (this.state !== 'Connecting') {
      // Like SignalR: stop() during start() fails the start.
      throw new Error('The connection was stopped during negotiation.');
    }
    this.state = 'Connected';
  }

  async stop(): Promise<void> {
    this.stopCount++;
    if (this.stopGate) {
      await this.stopGate;
    }
    if (this.stopError) {
      throw this.stopError;
    }
    const wasConnected = this.state === 'Connected' || this.state === 'Reconnecting';
    this.state = 'Disconnected';
    if (wasConnected) {
      for (const cb of this.#close) {
        cb(undefined);
      }
    }
  }

  /** Mirror the gateway's event before returning an accepted confirmation. */
  autoAck = true;
  invoke<T = unknown>(method: string, ...args: unknown[]): Promise<T> {
    this.invocations.push({ method, args });
    const result = this.onInvoke(this, method, args) as Promise<T>;
    if (method !== 'SubscribeSignals' || !this.autoAck) return result;
    return result.then((value) => {
      if ((value as SubscriptionAck | undefined)?.accepted === true) this.emit('SubscriptionAck', value);
      return value;
    });
  }

  on(method: string, handler: Handler): void {
    let set = this.#handlers.get(method);
    if (!set) {
      set = new Set();
      this.#handlers.set(method, set);
    }
    set.add(handler);
  }

  off(method: string, handler: Handler): void {
    this.#handlers.get(method)?.delete(handler);
  }

  onclose(callback: (error?: Error) => void): void {
    this.#close.push(callback);
  }

  onreconnecting(callback: (error?: Error) => void): void {
    this.#reconnecting.push(callback);
  }

  onreconnected(callback: (connectionId?: string) => void): void {
    this.#reconnected.push(callback);
  }

  /** Delivers a server event as SignalR would (handlers receive the parsed payload). */
  emit(event: string, payload: unknown): void {
    for (const handler of this.#handlers.get(event) ?? []) {
      (handler as (arg: unknown) => void)(payload);
    }
  }

  simulateReconnecting(error = new Error('socket lost')): void {
    this.state = 'Reconnecting';
    for (const cb of this.#reconnecting) {
      cb(error);
    }
  }

  simulateReconnected(connectionId = 'connection-2'): void {
    this.state = 'Connected';
    for (const cb of this.#reconnected) {
      cb(connectionId);
    }
  }

  simulateClose(error?: Error): void {
    this.state = 'Disconnected';
    for (const cb of this.#close) {
      cb(error);
    }
  }

  wireId(index = 0): string {
    const request = this.subscribeRequests()[index];
    if (!request) throw new Error('Missing SubscribeSignals invocation');
    return request.subscriptionId;
  }

  subscribeRequests(): { subscriptionId: string; streams: unknown[]; includeSnapshot: boolean }[] {
    return this.invocations
      .filter((i) => i.method === 'SubscribeSignals')
      .map((i) => i.args[0] as { subscriptionId: string; streams: unknown[]; includeSnapshot: boolean });
  }
}

/** A factory that records every hub it creates. */
export function hubFactory(configure?: (hub: FakeHub) => void): { factory: HubConnectionFactory; hubs: FakeHub[] } {
  const hubs: FakeHub[] = [];
  return {
    hubs,
    factory: () => {
      const hub = new FakeHub();
      configure?.(hub);
      hubs.push(hub);
      return hub;
    },
  };
}

export const KEY = { providerId: 'test.source', entityId: 'e-1', signalId: 'test.level' } as const;

export function observation(sequence: number, value: unknown = sequence): SignalObservation {
  return {
    providerId: KEY.providerId,
    entityId: KEY.entityId,
    signalId: KEY.signalId,
    reportId: 'test.report',
    observationRef: `ref-${sequence}`,
    catalogRevision: 'rev-1',
    gatewaySessionId: 'session-1',
    ingestionSequence: String(sequence),
    sourceTimestamp: '2026-01-01T10:00:00.0000000Z',
    receivedTimestamp: '2026-01-01T10:00:00.0100000Z',
    effectiveTimestamp: '2026-01-01T10:00:00.0000000Z',
    value,
    availability: 'present',
    validity: 'valid',
    flags: [],
  };
}

export function ack(subscriptionId: string, accepted = true): SubscriptionAck {
  return {
    gatewaySessionId: 'session-1',
    generation: '1',
    subscriptionId,
    revision: accepted ? 1 : 0,
    accepted,
    ...(accepted
      ? { effective: { delivery: 'everyObservation', qualityPolicy: 'allObservations', includeSnapshot: true } }
      : {}),
    rejections: accepted
      ? []
      : [{ stream: KEY, code: 'UNKNOWN_STREAM', detail: "Signal 'test.level' is not in the catalog." }],
  };
}

export function batch(subscriptionId: string, batchSequence: number, ...sequences: number[]): SignalBatch {
  return {
    gatewaySessionId: 'session-1',
    generation: '1',
    subscriptionId,
    subscriptionRevision: 1,
    batchSequence: String(batchSequence),
    observations: sequences.map((s) => observation(s)),
  };
}

export function snapshotChunk(subscriptionId: string, value: unknown): SnapshotChunk {
  return {
    gatewaySessionId: 'session-1',
    generation: '1',
    subscriptionId,
    subscriptionRevision: 1,
    boundarySequence: '10',
    states: [
      {
        providerId: KEY.providerId,
        entityId: KEY.entityId,
        signalId: KEY.signalId,
        latest: observation(10, value),
        lastValid: observation(10, value),
        freshness: 'fresh',
        evaluatedAt: '2026-01-01T10:00:01.0000000Z',
      },
    ],
  };
}

export function snapshotComplete(subscriptionId: string): SnapshotComplete {
  return {
    gatewaySessionId: 'session-1',
    generation: '1',
    subscriptionId,
    subscriptionRevision: 1,
    boundarySequence: '10',
  };
}

/** Lets queued microtasks and timers run. */
export const tick = (ms = 0): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));
