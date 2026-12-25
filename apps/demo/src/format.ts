import { MoavApiError, MoavSubscriptionError, isLosslessNumber as isSdkNumber, observationValue } from '@moav/client';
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
    isSdkNumber(value) ||
    (typeof value === 'object' &&
      value !== null &&
      (value as { isLosslessNumber?: unknown }).isLosslessNumber === true &&
      typeof (value as { value?: unknown }).value === 'string')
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

const UTC_TIME = /^(\d{4}-\d{2}-\d{2})T(\d{2}:\d{2}:\d{2})(?:\.(\d+))?(?:Z|\+00:00)$/;

/**
 * The one way times are shown: `2026-01-31 09:30:00.125`, in UTC and cut (never rounded) to milliseconds. Text that is
 * not a UTC timestamp is returned unchanged.
 */
export function formatTimestamp(timestamp: string, timeOnly = false): string {
  const match = UTC_TIME.exec(timestamp);
  if (!match) {
    return timestamp;
  }
  const time = `${match[2] ?? ''}.${(match[3] ?? '').padEnd(3, '0').slice(0, 3)}`;
  return timeOnly ? time : `${match[1] ?? ''} ${time}`;
}

/** A clock time of a chart axis, in UTC to the second. */
export function formatClock(milliseconds: number): string {
  return new Date(milliseconds).toISOString().slice(11, 19);
}

/** A whole number with thousands separators, from a number or an exact decimal string. */
export function formatCount(count: number | string): string {
  return String(count).replace(/\B(?=(\d{3})+$)/g, ',');
}

/** An axis label: at most three decimals. Exact values are shown elsewhere. */
export function formatAxis(value: number): string {
  return value.toLocaleString('en', { maximumFractionDigits: 3 });
}

export function formatDuration(milliseconds: number): string {
  if (milliseconds < 1000) return `${formatAxis(Math.round(milliseconds))} ms`;
  if (milliseconds < 60_000) return `${formatAxis(milliseconds / 1000)} s`;
  return `${formatAxis(milliseconds / 60_000)} min`;
}

export function formatBytes(bytes: number): string {
  if (bytes < 1000) return `${bytes} bytes`;
  const [value, unit] = bytes < 1_000_000 ? [bytes / 1000, 'kB'] : [bytes / 1_000_000, 'MB'];
  return `${value.toLocaleString('en', { maximumFractionDigits: 1 })} ${unit}`;
}

/** An identifier of the wire in words: `everyObservation` becomes `every observation`. */
export function inWords(identifier: string): string {
  return identifier.replace(/(?<=[a-z0-9])[A-Z]/g, (letter) => ` ${letter.toLowerCase()}`);
}

/** JSON text that keeps numbers the SDK could not hold in a `number` exactly as received. */
export function exactJson(value: unknown, indent = ''): string {
  if (isLosslessNumber(value)) {
    return value.value;
  }
  if (value === null || typeof value !== 'object') {
    return JSON.stringify(value) ?? 'null';
  }
  const inner = `${indent}  `;
  const list = Array.isArray(value);
  const parts = list
    ? value.map((v) => exactJson(v, inner))
    : Object.entries(value).map(([k, v]) => `${JSON.stringify(k)}: ${exactJson(v, inner)}`);
  const [open, close] = list ? ['[', ']'] : ['{', '}'];
  return parts.length ? `${open}\n${inner}${parts.join(`,\n${inner}`)}\n${indent}${close}` : `${open}${close}`;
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
