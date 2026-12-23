/** Optional logger. Every method is optional; `console` satisfies it. The SDK logs nothing without one. */
export interface MoavLogger {
  debug?(message: string): void;
  info?(message: string): void;
  warn?(message: string): void;
  error?(message: string): void;
}

/** Diagnostics must never interrupt protocol handling or transport cleanup. */
export function safeLogger(logger?: MoavLogger): MoavLogger | undefined {
  if (!logger) return undefined;
  const method = (level: keyof MoavLogger) => (message: string) => {
    try {
      const result: unknown = logger[level]?.(message);
      if (result !== undefined) void Promise.resolve(result).catch(() => undefined);
    } catch {
      // A failed logger cannot report its own failure.
    }
  };
  return { debug: method('debug'), info: method('info'), warn: method('warn'), error: method('error') };
}

export function subscriptionContext(route: { subscriptionId: string; wireId: string }): string {
  return `subscriptionId=${JSON.stringify(route.subscriptionId)} wireId=${route.wireId}`;
}
