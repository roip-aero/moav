import type { DeliveryGap, ProblemDetails, StreamRejection } from './types.js';

/** Base class of every error raised by `@moav/client`. Abort errors are the caller's `signal.reason` instead. */
export class MoavError extends Error {
  constructor(message: string, options?: { cause?: unknown }) {
    super(message, options);
    this.name = new.target.name;
  }
}

/** The gateway answered a REST request with a non-success status (usually an RFC 9457 problem response). */
export class MoavApiError extends MoavError {
  /** HTTP status. */
  readonly status: number;
  /** Stable error code from the problem `code` extension, e.g. `UNKNOWN_STREAM`, when supplied. */
  readonly code: string | undefined;
  /** Trace identifier of the failed request, when supplied. */
  readonly traceId: string | undefined;
  /** Field or stream errors from the problem `errors` extension (stream rejections for current queries). */
  readonly errors: unknown;
  /** The parsed problem body, when the response was JSON. */
  readonly problem: ProblemDetails | undefined;

  constructor(status: number, problem: ProblemDetails | undefined, message?: string) {
    const code = typeof problem?.code === 'string' ? problem.code : undefined;
    const detail = typeof problem?.detail === 'string' ? problem.detail : problem?.title;
    super(
      message ?? `Gateway request failed with HTTP ${status}${code ? ` ${code}` : ''}${detail ? `: ${detail}` : ''}`,
    );
    this.status = status;
    this.code = code;
    this.traceId = typeof problem?.traceId === 'string' ? problem.traceId : undefined;
    this.errors = problem?.errors;
    this.problem = problem;
  }

  /** Stream rejections carried in `errors` (current signal queries), or an empty list. */
  get rejections(): readonly StreamRejection[] {
    return Array.isArray(this.errors) ? (this.errors as StreamRejection[]) : [];
  }
}

/** The gateway API major version differs from the one this SDK supports. */
export class MoavCompatibilityError extends MoavError {
  readonly serverApiVersion: string | undefined;
  readonly supportedMajor: number;

  constructor(serverApiVersion: string | undefined, supportedMajor: number) {
    super(
      `Gateway API version '${serverApiVersion ?? '(missing)'}' is incompatible; this client supports ${supportedMajor}.x.`,
    );
    this.serverApiVersion = serverApiVersion;
    this.supportedMajor = supportedMajor;
  }
}

/** A subscription request was rejected, as a whole (`code`) and/or per stream (`rejections`). */
export class MoavSubscriptionError extends MoavError {
  /** Stable error code, e.g. `UNKNOWN_STREAM`, `DUPLICATE_SUBSCRIPTION`, `LIMIT_EXCEEDED` or `BUFFER_OVERFLOW`. */
  readonly code: string;
  /** Every rejected stream with its reason. Empty for request-level failures. */
  readonly rejections: readonly StreamRejection[];
  readonly subscriptionId: string;

  constructor(
    code: string,
    message: string,
    subscriptionId: string,
    rejections: readonly StreamRejection[] = [],
    options?: { cause?: unknown },
  ) {
    super(message, options);
    this.code = code;
    this.subscriptionId = subscriptionId;
    this.rejections = rejections;
  }
}

/**
 * The gateway reported lost observations (`DeliveryGap`) and closed the subscription. Code `DELIVERY_GAP`; subscribe
 * again (normally with a snapshot) to reinitialize.
 */
export class MoavDeliveryGapError extends MoavSubscriptionError {
  readonly gap: DeliveryGap;

  constructor(gap: DeliveryGap) {
    super(
      'DELIVERY_GAP',
      `Subscription '${gap.subscriptionId}' lost ${gap.lost} observation(s) after batch ${gap.afterBatchSequence} (${gap.reason}); the gateway closed it.`,
      gap.subscriptionId,
    );
    this.gap = gap;
  }
}

/** The gateway could not be reached, a request timed out, or the real-time connection is unavailable or was lost. */
export class MoavConnectionError extends MoavError {
  /** True when the failure was a per-attempt request timeout. */
  readonly timedOut: boolean;

  constructor(message: string, options?: { cause?: unknown; timedOut?: boolean }) {
    super(message, options?.cause === undefined ? undefined : { cause: options.cause });
    this.timedOut = options?.timedOut ?? false;
  }
}

/**
 * The gateway refused the real-time connection because it already serves its maximum number of connections.
 * `connect()` does not retry it: close an unused connection, or try again later with backoff. An automatic reconnect
 * that meets the limit keeps retrying with backoff and rejects the current `connect()` waiters with this error.
 */
export class MoavConnectionLimitError extends MoavConnectionError {
  /** Stable error code. */
  readonly code = 'CONNECTION_LIMIT_EXCEEDED';

  constructor(options?: { cause?: unknown }) {
    super('The gateway reached its connection limit. Close an unused connection or retry later with backoff.', options);
  }
}

/**
 * The gateway sent a body or hub envelope that violates the wire contract: a missing or mistyped field, an int64 that is
 * not a decimal string, a malformed timestamp, an unknown enum string, or `value`/`availability` disagreement.
 */
export class MoavProtocolError extends MoavError {
  /** JSON path of the offending element, e.g. `$.observations[0].ingestionSequence`. */
  readonly path: string;
  /** What was being read, e.g. `SignalBatch` or `GET system/info`. */
  readonly context: string;

  constructor(context: string, path: string, problem: string) {
    super(`Invalid ${context} from the gateway: ${path} ${problem}.`);
    this.context = context;
    this.path = path;
  }
}

/**
 * A payload or descriptor did not satisfy a typed consumer's contract or its JSON Schema. The data is never exposed.
 */
export class MoavValidationError extends MoavError {
  /** What was being read, e.g. `typed report`. */
  readonly context: string;
  /** JSON Pointer of the offending payload location, empty for the whole payload or a descriptor. */
  readonly path: string;

  constructor(context: string, path: string, problem: string, options?: { cause?: unknown }) {
    super(`Validation of ${context} failed${path ? ` at ${path}` : ''}: ${problem}.`, options);
    this.context = context;
    this.path = path;
  }
}

/** The client or handle was disposed. */
export class MoavDisposedError extends MoavError {
  constructor(what = 'CommunicationClient') {
    super(`${what} has been disposed.`);
  }
}
