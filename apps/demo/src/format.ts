import { MoavApiError, MoavSubscriptionError, observationValue } from '@moav/client';
import type { SignalObservation } from '@moav/client';

/**
 * Exact text of a JSON value, never converted through `number`: strings (int64, uint64 and decimal values are exact
 * decimal strings) are shown as they are; a lossless-number object (`{ isLosslessNumber: true, value: '…' }`, as
 * produced by lossless JSON parsers) shows its digits; anything else is shown as JSON.
 */
export function exactText(value: unknown): string {
  if (typeof value === 'string') {
    return value;
  }
  if (isLosslessNumber(value)) {
    return value.value;
  }
  return JSON.stringify(value);
}

function isLosslessNumber(value: unknown): value is { readonly isLosslessNumber: true; readonly value: string } {
  return (
    typeof value === 'object' &&
    value !== null &&
    (value as { isLosslessNumber?: unknown }).isLosslessNumber === true &&
    typeof (value as { value?: unknown }).value === 'string'
  );
}

/**
 * Displays an observation's value exactly as received, keeping an explicit `null` apart from a missing value.
 */
export function formatValue(observation: SignalObservation, unit: string | undefined): string {
  const value = observationValue(observation);
  switch (value.kind) {
    case 'absent':
      return '(absent)';
    case 'null':
      return 'null';
    case 'present': {
      const text = exactText(value.value);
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
