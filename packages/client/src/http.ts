import { abortReason, delay, linkSignals, scheduleTimeout, throwIfAborted } from './abort.js';
import { MoavApiError, MoavConnectionError, MoavProtocolError } from './errors.js';
import { parseJson } from './json.js';
import type { MoavLogger } from './logger.js';
import type { ProblemDetails } from './types.js';

/** Retry policy for safe REST calls. */
export interface RetryOptions {
  /** Total attempts including the first. Default 3. Use 1 to disable retries. */
  readonly maxAttempts?: number;
  /** Base backoff before jitter, doubled per retry. Default 250 ms. */
  readonly baseDelayMs?: number;
  /** Ceiling for one backoff and for an honoured `Retry-After`. Default 10 000 ms. */
  readonly maxDelayMs?: number;
}

export type FetchLike = (input: string, init: RequestInit) => Promise<Response>;

export interface RestTransportOptions {
  readonly baseUrl: string;
  readonly fetch: FetchLike;
  readonly requestTimeoutMs: number;
  readonly applicationId: string | undefined;
  readonly retry: Required<RetryOptions>;
  readonly random: () => number;
  readonly logger: MoavLogger | undefined;
}

export interface RestRequest {
  readonly method: 'GET' | 'POST';
  /** Path below `/api/v1/`, without a leading slash. */
  readonly path: string;
  readonly query?: Readonly<Record<string, string | number | undefined>>;
  readonly body?: unknown;
  readonly serializedBody?: string;
  readonly headers?: Readonly<Record<string, string>>;
  /** Safe to repeat: retried on transient failures. */
  readonly idempotent: boolean;
  readonly signal?: AbortSignal | undefined;
}

export interface RestResponse<T> {
  readonly status: number;
  readonly headers: Headers;
  /** Parsed JSON body; undefined for 304 and empty bodies. */
  readonly body: T | undefined;
}

/** Header carrying the optional, authority-free application identity. */
export const APPLICATION_ID_HEADER = 'X-Moav-Application-Id';

const API_PREFIX = '/api/v1/';

/** Status codes retried for safe calls: timeouts, throttling and transient server errors (501 is permanent). */
export function isRetryableStatus(status: number): boolean {
  return status === 408 || status === 429 || (status >= 500 && status !== 501);
}

/**
 * Parses `Retry-After` (delta seconds or HTTP date) into milliseconds, or undefined when absent or unparsable.
 * Negative results (dates in the past) become 0.
 */
export function parseRetryAfter(value: string | null, now: number = Date.now()): number | undefined {
  if (value === null) {
    return undefined;
  }
  const trimmed = value.trim();
  if (/^\d+$/.test(trimmed)) {
    return Number(trimmed) * 1000;
  }
  const date = Date.parse(trimmed);
  return Number.isNaN(date) ? undefined : Math.max(0, date - now);
}

/** REST transport with per-attempt timeouts, problem mapping and the single retry owner for safe calls. */
export class RestTransport {
  readonly #options: RestTransportOptions;

  constructor(options: RestTransportOptions) {
    this.#options = options;
  }

  url(path: string, query?: RestRequest['query']): string {
    const base = this.#options.baseUrl.replace(/\/+$/, '');
    let url = `${base}${API_PREFIX}${path}`;
    if (query) {
      const params = new URLSearchParams();
      for (const [key, value] of Object.entries(query)) {
        if (value !== undefined) {
          params.append(key, String(value));
        }
      }
      const text = params.toString();
      if (text) {
        url += `?${text}`;
      }
    }
    return url;
  }

  async download(body: unknown, signal: AbortSignal) {
    const headers: Record<string, string> = { 'Content-Type': 'application/json' };
    if (this.#options.applicationId) headers[APPLICATION_ID_HEADER] = this.#options.applicationId;
    const response = await this.#options.fetch(this.url('history/export'), {
      method: 'POST',
      headers,
      body: JSON.stringify(body),
      signal,
    });
    if (response.status !== 200) throw new MoavApiError(response.status, parseProblem(await response.text()));
    return response;
  }
  get timeout() {
    return this.#options.requestTimeoutMs;
  }
  async send<T>(request: RestRequest): Promise<RestResponse<T>> {
    const { retry } = this.#options;
    const attempts = request.idempotent ? Math.min(3, Math.max(1, retry.maxAttempts || 1)) : 1;
    for (let attempt = 1; ; attempt++) {
      throwIfAborted(request.signal);
      let failure: MoavApiError | MoavConnectionError;
      let retryAfterMs: number | undefined;
      try {
        const response = await this.#attempt(request);
        if ((response.status >= 200 && response.status < 300) || response.status === 304) {
          return { status: response.status, headers: response.headers, body: parseBody<T>(response, request) };
        }
        failure = new MoavApiError(response.status, parseProblem(response.text));
        if (!isRetryableStatus(response.status)) {
          throw failure;
        }
        retryAfterMs = parseRetryAfter(response.headers.get('Retry-After'));
      } catch (error) {
        if (!(error instanceof MoavConnectionError)) {
          throw error;
        }
        failure = error;
      }

      if (attempt >= attempts || (retryAfterMs !== undefined && retryAfterMs > retry.maxDelayMs)) {
        // Out of attempts, or the server asks for a longer pause than this client waits: report the last failure.
        throw failure;
      }
      const backoff = retryAfterMs ?? this.#backoff(attempt);
      this.#options.logger?.debug?.(
        `moav: retrying ${request.method} ${request.path} in ${Math.round(backoff)} ms (attempt ${attempt + 1} of ${attempts})`,
      );
      await delay(backoff, request.signal);
    }
  }

  /** Exponential backoff with jitter in [50 %, 100 %] of the nominal delay. */
  #backoff(attempt: number): number {
    const { baseDelayMs, maxDelayMs } = this.#options.retry;
    const nominal = Math.min(maxDelayMs, baseDelayMs * 2 ** (attempt - 1));
    return nominal * (0.5 + this.#options.random() / 2);
  }

  async #attempt(request: RestRequest): Promise<RawResponse> {
    const timeout = new AbortController();
    const timeoutMs = this.#options.requestTimeoutMs;
    const timer = scheduleTimeout(() => timeout.abort(), timeoutMs);
    const linked = linkSignals(request.signal, timeout.signal);
    const headers: Record<string, string> = {
      Accept: 'application/json, application/problem+json',
      ...request.headers,
    };
    if (this.#options.applicationId !== undefined) {
      headers[APPLICATION_ID_HEADER] = this.#options.applicationId;
    }
    const init: RequestInit = { method: request.method, headers, signal: linked.signal };
    if (request.body !== undefined || request.serializedBody !== undefined) {
      headers['Content-Type'] = 'application/json';
      init.body = request.serializedBody ?? JSON.stringify(request.body);
    }
    try {
      const response = await this.#options.fetch(this.url(request.path, request.query), init);
      // Read the body inside the timeout window so a stalled body also times out.
      const text = response.status === 204 || response.status === 304 ? '' : await response.text();
      return { status: response.status, headers: response.headers, text };
    } catch (error) {
      if (request.signal?.aborted) {
        throw abortReason(request.signal);
      }
      if (timeout.signal.aborted) {
        throw new MoavConnectionError(`${request.method} ${request.path} timed out after ${timeoutMs} ms.`, {
          cause: error,
          timedOut: true,
        });
      }
      throw new MoavConnectionError(`${request.method} ${request.path} failed: ${describe(error)}`, { cause: error });
    } finally {
      clearTimeout(timer);
      linked.dispose();
    }
  }
}

interface RawResponse {
  readonly status: number;
  readonly headers: Headers;
  readonly text: string;
}

function parseBody<T>(response: RawResponse, request: RestRequest): T | undefined {
  if (response.text === '') {
    return undefined;
  }
  try {
    return parseJson(response.text) as T;
  } catch (error) {
    throw new MoavProtocolError(
      `${request.method} ${request.path} response (HTTP ${response.status})`,
      '$',
      `is not valid JSON (${describe(error)})`,
    );
  }
}

function parseProblem(text: string): ProblemDetails | undefined {
  if (text === '') {
    return undefined;
  }
  try {
    const parsed: unknown = parseJson(text);
    return typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed)
      ? (parsed as ProblemDetails)
      : undefined;
  } catch {
    return undefined;
  }
}

function describe(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}
