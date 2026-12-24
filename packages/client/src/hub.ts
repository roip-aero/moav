import { HubConnectionBuilder, JsonHubProtocol, LogLevel, MessageType } from '@microsoft/signalr';
import type { HubMessage, ILogger, IRetryPolicy, RetryContext } from '@microsoft/signalr';
import { MoavConnectionLimitError } from './errors.js';
import { parseJson } from './json.js';
import type { MoavLogger } from './logger.js';

/** Hub route relative to the gateway base URL. */
export const HUB_PATH = '/hubs/v1/communication';

/**
 * Nominal delays of the real-time connection retries (ms): immediately, then 1, 2, 5, 10 and 30 s, then every 30 s until
 * stopped (sdk.md). Each delay is jittered by ±20 % and never exceeds {@link MAX_RETRY_DELAY_MS}. The same schedule
 * drives automatic reconnects and a failing initial `connect()`. Subscriptions are not recovered in M1.
 */
export const RECONNECT_DELAYS_MS: readonly number[] = [0, 1000, 2000, 5000, 10000, 30000];

/** Upper bound of any retry delay, jitter included. */
export const MAX_RETRY_DELAY_MS = 30_000;

/** Applies ±20 % jitter to a nominal delay (0 stays 0), capped at {@link MAX_RETRY_DELAY_MS}. */
export function jitter(delayMs: number, random: () => number = Math.random): number {
  return delayMs === 0 ? 0 : Math.min(MAX_RETRY_DELAY_MS, Math.round(delayMs * (0.8 + random() * 0.4)));
}

/** Delay before retry number `previousRetryCount + 1`: the schedule, then the last (capped) delay forever. */
export function retryDelay(previousRetryCount: number, random: () => number = Math.random): number {
  const index = Math.min(previousRetryCount, RECONNECT_DELAYS_MS.length - 1);
  return jitter(RECONNECT_DELAYS_MS[index] ?? MAX_RETRY_DELAY_MS, random);
}

/** Shortest wait after the gateway refused a reconnect attempt for its connection limit (ms). */
export const MIN_CONNECTION_LIMIT_DELAY_MS = 1000;

/**
 * The connection-limit failure `error` reports, or undefined. Negotiation answers 429 (SignalR only keeps the status in
 * the message); a connection refused after the handshake is closed with a hub error carrying the code.
 */
export function asConnectionLimit(error: unknown): MoavConnectionLimitError | undefined {
  if (error instanceof MoavConnectionLimitError) return error;
  if (!(error instanceof Error)) return undefined;
  const limited =
    (error as { statusCode?: unknown }).statusCode === 429 ||
    /CONNECTION_LIMIT_EXCEEDED|Status code '429'/.test(error.message);
  return limited ? new MoavConnectionLimitError({ cause: error }) : undefined;
}

/** Jittered automatic-reconnect policy that never gives up; reconnecting ends only when the connection is stopped. */
export class JitteredRetryPolicy implements IRetryPolicy {
  readonly #random: () => number;
  readonly #limited: ((error: MoavConnectionLimitError) => void) | undefined;

  constructor(random: () => number = Math.random, connectionLimited?: (error: MoavConnectionLimitError) => void) {
    this.#random = random;
    this.#limited = connectionLimited;
  }

  nextRetryDelayInMilliseconds(context: RetryContext): number {
    const delayMs = retryDelay(context.previousRetryCount, this.#random);
    const limit = asConnectionLimit(context.retryReason);
    if (!limit) return delayMs;
    // Never the immediate retry: a full gateway is not asked again at once.
    this.#limited?.(limit);
    return Math.max(delayMs, MIN_CONNECTION_LIMIT_DELAY_MS);
  }
}

const RECORD_SEPARATOR = '\u001e';

/**
 * SignalR JSON hub protocol that parses frames with the SDK's lossless JSON parser, so numbers inside hub payloads that
 * a double cannot represent arrive as `LosslessNumber` instead of being rounded. Writing is unchanged.
 */
export class LosslessJsonHubProtocol extends JsonHubProtocol {
  override parseMessages(input: string, logger: ILogger): HubMessage[] {
    if (typeof input !== 'string') {
      throw new Error('Invalid input for JSON hub protocol. Expected a string.');
    }
    if (!input) {
      return [];
    }
    if (!input.endsWith(RECORD_SEPARATOR)) {
      throw new Error('Message is incomplete.');
    }
    const frames = input.split(RECORD_SEPARATOR);
    frames.pop();
    const messages: HubMessage[] = [];
    for (const frame of frames) {
      const message = parseJson(frame) as { type?: unknown; target?: unknown; invocationId?: unknown } | null;
      if (typeof message !== 'object' || message === null || typeof message.type !== 'number') {
        throw new Error('Invalid payload.');
      }
      switch (message.type) {
        case MessageType.Invocation:
          if (typeof message.target !== 'string' || message.target === '') {
            throw new Error('Invalid payload for Invocation message.');
          }
          break;
        case MessageType.StreamItem:
        case MessageType.Completion:
          if (typeof message.invocationId !== 'string' || message.invocationId === '') {
            throw new Error('Invalid payload for Completion message.');
          }
          break;
        case MessageType.Ping:
        case MessageType.Close:
        case MessageType.Ack:
        case MessageType.Sequence:
          break;
        default:
          logger.log(LogLevel.Information, `Unknown message type '${String(message.type)}' ignored.`);
          continue;
      }
      messages.push(message as HubMessage);
    }
    return messages;
  }
}

/**
 * The subset of `@microsoft/signalr`'s `HubConnection` the client uses. Tests inject fakes through
 * `CommunicationClientOptions.hubConnectionFactory`.
 */
export interface HubConnectionLike {
  /** `Disconnected`, `Connecting`, `Connected`, `Disconnecting` or `Reconnecting`. */
  readonly state: string;
  start(): Promise<void>;
  stop(): Promise<void>;
  invoke<T = unknown>(methodName: string, ...args: unknown[]): Promise<T>;
  on(methodName: string, handler: (...args: never[]) => void): void;
  off(methodName: string, handler: (...args: never[]) => void): void;
  onclose(callback: (error?: Error) => void): void;
  onreconnecting(callback: (error?: Error) => void): void;
  onreconnected(callback: (connectionId?: string) => void): void;
}

export interface HubConnectionFactoryOptions {
  /** Absolute hub URL. */
  readonly url: string;
  readonly headers: Readonly<Record<string, string>>;
  readonly logger: MoavLogger | undefined;
  /** To be called when an automatic reconnect attempt is refused for the gateway's connection limit. */
  readonly onConnectionLimit?: ((error: MoavConnectionLimitError) => void) | undefined;
}

export type HubConnectionFactory = (options: HubConnectionFactoryOptions) => HubConnectionLike;

/** Default factory: lossless JSON hub protocol with jittered automatic reconnect. */
export const createSignalRConnection: HubConnectionFactory = (options) =>
  new HubConnectionBuilder()
    .withUrl(options.url, { headers: { ...options.headers } })
    .withHubProtocol(new LosslessJsonHubProtocol())
    .withAutomaticReconnect(new JitteredRetryPolicy(Math.random, options.onConnectionLimit))
    .configureLogging(adaptLogger(options.logger))
    .build();

function adaptLogger(logger: MoavLogger | undefined): ILogger {
  return {
    log(level: LogLevel, message: string): void {
      if (!logger) {
        return;
      }
      const text = `signalr: ${message}`;
      if (level >= LogLevel.Error) {
        logger.error?.(text);
      } else if (level === LogLevel.Warning) {
        logger.warn?.(text);
      } else if (level === LogLevel.Information) {
        logger.info?.(text);
      } else {
        logger.debug?.(text);
      }
    },
  };
}
