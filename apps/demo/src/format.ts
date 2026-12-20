import { MoavApiError, MoavSubscriptionError, observationValue } from '@moav/client';
import type { SignalObservation } from '@moav/client';

/**
 * Displays an observation's value exactly as received (64-bit integers stay decimal strings), keeping an explicit
 * `null` apart from a missing value.
 */
export function formatValue(observation: SignalObservation, unit: string | undefined): string {
  const value = observationValue(observation);
  switch (value.kind) {
    case 'absent':
      return '(absent)';
    case 'null':
      return 'null';
    case 'present': {
      const text = typeof value.value === 'string' ? value.value : JSON.stringify(value.value);
      return unit ? `${text} ${unit}` : text;
    }
  }
}

/**
 * Local-time rendering of an ISO 8601 timestamp, shown next to the exact string. Returns `''` when the string does not
 * parse. The exact string is never replaced.
 */
export function formatLocalTime(timestamp: string | undefined): string {
  if (timestamp === undefined) {
    return '';
  }
  const parsed = new Date(timestamp);
  return Number.isNaN(parsed.getTime()) ? '' : parsed.toLocaleString();
}

/** Human-readable description of an SDK or unexpected error. */
export function describeError(error: unknown): string {
  if (error instanceof MoavApiError) {
    return `${error.message}${error.traceId ? ` (trace ${error.traceId})` : ''}`;
  }
  if (error instanceof MoavSubscriptionError) {
    const rejections = error.rejections.map((r) => `${r.code}: ${r.detail}`).join('; ');
    return rejections ? `${error.message} (${rejections})` : error.message;
  }
  if (error instanceof Error) {
    return error.message || error.name;
  }
  return String(error);
}
