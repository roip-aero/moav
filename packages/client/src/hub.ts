import { HubConnectionBuilder, LogLevel } from '@microsoft/signalr';
import type { ILogger } from '@microsoft/signalr';
import type { MoavLogger } from './logger.js';

/** Hub route relative to the gateway base URL. */
export const HUB_PATH = '/hubs/v1/communication';

/** Reconnect delays of the real-time connection (ms). Full subscription recovery is not part of M1. */
export const RECONNECT_DELAYS_MS: readonly number[] = [0, 1000, 2000, 5000, 10000, 30000];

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
}

export type HubConnectionFactory = (options: HubConnectionFactoryOptions) => HubConnectionLike;

/** Default factory: SignalR JSON protocol with automatic reconnect. */
export const createSignalRConnection: HubConnectionFactory = (options) =>
  new HubConnectionBuilder()
    .withUrl(options.url, { headers: { ...options.headers } })
    .withAutomaticReconnect([...RECONNECT_DELAYS_MS])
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
