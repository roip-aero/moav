import type { components, paths } from './generated/rest.js';
import type { CallOptions, CommunicationClient } from './client.js';
import { Reader } from './validate.js';
import { LosslessNumber } from './json.js';
import { delay, linkSignals, throwIfAborted } from './abort.js';
import { MoavDisposedError } from './errors.js';

type Rest = components['schemas'];
export type OperationDescriptor = Rest['OperationDescriptor'];
export type SubmitRequest = Rest['SubmitRequest'];
export type RequestAccepted = Rest['RequestAccepted'];
export type RequestStatus = Rest['RequestStatus'];
export type RequestSummary = Rest['RequestSummary'];
export type RequestEvent = Rest['RequestEvent'];
export type RequestQuery = NonNullable<paths['/api/v1/requests']['get']['parameters']['query']>;
export type OperationQuery = NonNullable<paths['/api/v1/operations']['get']['parameters']['query']>;
export type EventQuery = NonNullable<paths['/api/v1/requests/{requestId}/events']['get']['parameters']['query']>;
type Base = Omit<Rest['RequestDetail'], 'status' | 'outcome'>;
type Active = 'accepted' | 'running' | 'cancellationRequested';
type Terminal = Exclude<RequestStatus, Active>;
export type RequestOutcome = {
  [S in Terminal]: Base & {
    readonly status: S;
    readonly outcome: Rest['RequestOutcome'] &
      (S extends 'succeeded' ? { readonly result: unknown; readonly error?: never } : { readonly result?: never });
  };
}[Terminal];
export type RequestDetail = RequestOutcome | (Base & { readonly status: Active; readonly outcome?: never });

const r = new Reader('Request');
const statuses = [
  'accepted',
  'running',
  'cancellationRequested',
  'succeeded',
  'failed',
  'cancelled',
  'timedOut',
  'indeterminate',
];
type Json = Record<string, unknown>;
export function positive(o: Json, key: string, path = '$') {
  r.int64(o, key, path);
  if (BigInt(o[key] as string) < 1n) r.fail(path + '.' + key, 'must be positive');
}
function identity(value: unknown, path: string, id?: string) {
  const o = r.object(value, path);
  const actual = r.string(o, 'requestId', path);
  if (!actual.trim() || (id !== undefined && id !== actual))
    r.fail(path + '.requestId', 'invalid or mismatched request ID');
  r.oneOf(o, 'status', statuses, path);
  positive(o, 'revision', path);
  return o;
}
export function acceptance(value: unknown, status: number) {
  if (status !== 202) r.fail('$', 'expected HTTP 202');
  const o = identity(value, '$');
  r.boolean(o, 'replayed', '$');
  return value as RequestAccepted;
}
function metadata(o: Json, path: string) {
  for (const k of ['providerId', 'operationId']) r.string(o, k, path);
  r.integer(o, 'operationVersion', path);
  for (const k of ['acceptedAt', 'updatedAt']) r.timestamp(o, k, path);
  for (const k of ['entityId', 'applicationId', 'clientId', 'correlationId']) r.optionalString(o, k, path);
}
function progress(o: Json, path: string) {
  if ('progress' in o) {
    const p = r.object(o['progress'], path + '.progress');
    r.optionalNumber(p, 'percent', path + '.progress');
    for (const key of ['stage', 'message']) r.optionalString(p, key, path + '.progress');
  }
}
export function readError(value: unknown, path: string) {
  const e = r.object(value, path);
  const code = r.string(e, 'code', path);
  const message = r.string(e, 'message', path);
  if (!code.trim() || !message.trim()) r.fail(path, 'expected nonempty code and message');
  return { code, message };
}
export function detail(value: unknown, id: string) {
  const o = identity(value, '$', id);
  metadata(o, '$');
  progress(o, '$');
  r.timestamp(o, 'deadline', '$');
  r.optionalTimestamp(o, 'cancellationRequestedAt', '$');
  if (!Object.hasOwn(o, 'input')) r.fail('$.input', 'required');
  if (statuses.slice(0, 3).includes(o['status'] as string)) {
    if ('outcome' in o) r.fail('$.outcome', 'unexpected before completion');
  } else {
    const result = r.object(o['outcome'], '$.outcome');
    r.timestamp(result, 'completedAt', '$.outcome');
    r.boolean(result, 'effectUncertain', '$.outcome');
    const success = o['status'] === 'succeeded';
    if (success !== Object.hasOwn(result, 'result') || (success && 'error' in result))
      r.fail('$.outcome', 'inconsistent result');
    if ('error' in result || o['status'] === 'failed') readError(result['error'], '$.outcome.error');
  }
  return value as RequestDetail;
}
function hasResult(o: Json, path: string) {
  if (o['hasResult'] !== (o['status'] === 'succeeded')) r.fail(path + '.hasResult', 'inconsistent with status');
}
export function event(value: unknown, path: string, id?: string) {
  const o = identity(value, path, id);
  hasResult(o, path);
  progress(o, path);
  r.timestamp(o, 'timestamp', path);
  if ('error' in o) readError(o['error'], path + '.error');
  return o;
}
export function operation(value: unknown) {
  r.operation(value, '$');
  return value as OperationDescriptor;
}
type Pages = {
  operations: Rest['PageOfOperationDescriptor'];
  requests: Rest['PageOfRequestSummary'];
  events: Rest['PageOfRequestEvent'];
};
export function requestPage<K extends keyof Pages>(kind: K, value: unknown, id?: string) {
  const o = r.object(value, '$');
  r.boolean(o, 'hasMore', '$');
  r.optionalString(o, 'revision', '$');
  r.optionalString(o, 'nextCursor', '$');
  if (o['hasMore'] && !o['nextCursor']) r.fail('$.nextCursor', 'required');
  r.list(o, 'items', '$', (v, p) => {
    if (kind === 'operations') r.operation(v, p);
    else if (kind === 'events') event(v, p, id);
    else {
      const item = identity(v, p);
      metadata(item, p);
      hasResult(item, p);
    }
  });
  return value as Pages[K];
}

// Serialize once before handing the bytes to the transport. JSON.stringify alone quotes LosslessNumber.
export function encode(value: unknown, depth = 0): string {
  if (depth > 512) throw new TypeError('JSON nesting too deep');
  if (value instanceof LosslessNumber) return new LosslessNumber(value.value).value;
  if (typeof value === 'number' && !Number.isFinite(value)) throw new TypeError('Expected finite JSON number');
  if (Array.isArray(value)) return '[' + Array.from(value, (v: unknown) => encode(v, depth + 1)).join(',') + ']';
  if (value !== null && typeof value === 'object') {
    if (Object.getPrototypeOf(value) !== Object.prototype && Object.getPrototypeOf(value) !== null)
      throw new TypeError('Expected plain JSON object');
    return (
      '{' +
      Object.entries(value)
        .map(([k, v]) => JSON.stringify(k) + ':' + encode(v, depth + 1))
        .join(',') +
      '}'
    );
  }
  const text = JSON.stringify(value);
  if (text === undefined) throw new TypeError('Expected JSON value');
  return text;
}

export interface RequestHandle {
  readonly accepted: RequestAccepted;
  readonly requestId: string;
  wait(options?: CallOptions): Promise<RequestOutcome>;
  cancel(options?: CallOptions): Promise<RequestDetail>;
  dispose(): void;
}
export function handle(client: CommunicationClient, accepted: RequestAccepted, lifetime: AbortSignal): RequestHandle {
  const controller = new AbortController();
  const requestId = accepted.requestId;
  async function run<T>(options: CallOptions, work: (signal: AbortSignal) => Promise<T>) {
    const linked = linkSignals(lifetime, controller.signal, options.signal);
    try {
      throwIfAborted(linked.signal);
      return await work(linked.signal);
    } finally {
      linked.dispose();
    }
  }
  return {
    requestId,
    accepted: Object.freeze(accepted),
    dispose() {
      controller.abort(new MoavDisposedError('RequestHandle'));
    },
    cancel(options = {}) {
      return run(options, (signal) => client.cancelRequest(requestId, { signal }));
    },
    wait(options = {}) {
      return run(options, async (signal) => {
        for (;;) {
          const current = await client.getRequest(requestId, { signal });
          throwIfAborted(signal);
          if (current.outcome && BigInt(current.revision) >= BigInt(accepted.revision)) return current;
          await delay(500, signal);
        }
      });
    },
  };
}
