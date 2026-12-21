/** Optional logger. Every method is optional; `console` satisfies it. The SDK logs nothing without one. */
export interface MoavLogger {
  debug?(message: string): void;
  info?(message: string): void;
  warn?(message: string): void;
  error?(message: string): void;
}
