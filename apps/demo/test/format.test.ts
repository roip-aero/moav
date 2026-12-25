import { MoavSubscriptionError } from '@moav/client';
import type { SignalObservation } from '@moav/client';
import { describe, expect, it } from 'vitest';
import {
  describeError,
  exactJson,
  exactText,
  formatBytes,
  formatCount,
  formatDuration,
  formatLocalTime,
  formatTimestamp,
  formatValue,
  inWords,
} from '../src/format';
import { observation } from './catalog-fixture';

const KEY = { providerId: 'p.one', entityId: 'e1', signalId: 'depth' };

describe('formatting', () => {
  it('shows values exactly, with the unit, and keeps null apart from absence', () => {
    expect(formatValue(observation(KEY, '1', { value: 12.5 }), 'm')).toBe('12.5 m');
    expect(formatValue(observation(KEY, '1', { value: '9007199254740993' }), undefined)).toBe('9007199254740993');
    expect(formatValue(observation(KEY, '1', { value: null, availability: 'null' }), 'm')).toBe('null');
    const absent: Record<string, unknown> = { ...observation(KEY, '1', { availability: 'absent' }) };
    delete absent['value'];
    expect(formatValue(absent as unknown as SignalObservation, 'm')).toBe('(absent)');
  });

  it('shows decimal values with every digit and never through number', () => {
    const digits = '12345678901234567890.123456789012345678';
    expect(formatValue(observation(KEY, '1', { value: digits }), 'credits')).toBe(`${digits} credits`);
    expect(formatValue(observation(KEY, '1', { value: '0.10' }), undefined)).toBe('0.10');
    // A lossless-number object (lossless JSON parsers) shows its exact digits.
    expect(exactText({ isLosslessNumber: true, value: '9007199254740993.000000000001' })).toBe(
      '9007199254740993.000000000001',
    );
    expect(exactText(1.5)).toBe('1.5');
    expect(exactText({ a: 1 })).toBe('{"a":1}');
  });

  it('renders a local time without touching invalid input', () => {
    expect(formatLocalTime('2026-01-01T10:00:00.1234567Z')).not.toBe('');
    expect(formatLocalTime('not a time')).toBe('');
    expect(formatLocalTime(undefined)).toBe('');
  });

  it('shows timestamps in one form, cut to milliseconds and never rounded', () => {
    expect(formatTimestamp('2026-01-31T09:30:00.9999999Z')).toBe('2026-01-31 09:30:00.999');
    expect(formatTimestamp('2026-01-31T09:30:00+00:00')).toBe('2026-01-31 09:30:00.000');
    expect(formatTimestamp('2026-01-31T09:30:00.5Z', true)).toBe('09:30:00.500');
    // Not UTC: unchanged rather than wrong.
    expect(formatTimestamp('2026-01-31T09:30:00+02:00')).toBe('2026-01-31T09:30:00+02:00');
  });

  it('shows counts, durations and sizes in one form', () => {
    expect(['999', 1000, '12345678901234567890'].map(formatCount)).toEqual([
      '999',
      '1,000',
      '12,345,678,901,234,567,890',
    ]);
    expect([250, 1500, 90_000].map(formatDuration)).toEqual(['250 ms', '1.5 s', '1.5 min']);
    expect([999, 1500, 2_000_000].map(formatBytes)).toEqual(['999 bytes', '1.5 kB', '2 MB']);
    expect(inWords('everyObservation')).toBe('every observation');
  });

  it('indents JSON and keeps the digits of lossless numbers', () => {
    const value = { a: [1, { isLosslessNumber: true, value: '9007199254740993' }], b: {}, c: null };
    expect(exactJson(value)).toBe('{\n  "a": [\n    1,\n    9007199254740993\n  ],\n  "b": {},\n  "c": null\n}');
  });

  it('describes subscription rejections', () => {
    const error = new MoavSubscriptionError('INVALID_REQUEST', 'Rejected.', 'sub-1', [
      { stream: KEY, code: 'UNKNOWN_STREAM', detail: 'unknown' },
    ]);
    expect(describeError(error)).toBe('Rejected. (UNKNOWN_STREAM: unknown)');
    expect(describeError('plain')).toBe('plain');
  });
});
