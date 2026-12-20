import { MoavSubscriptionError } from '@moav/client';
import type { SignalObservation } from '@moav/client';
import { describe, expect, it } from 'vitest';
import { describeError, formatLocalTime, formatValue } from '../src/format';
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

  it('renders a local time without touching invalid input', () => {
    expect(formatLocalTime('2026-01-01T10:00:00.1234567Z')).not.toBe('');
    expect(formatLocalTime('not a time')).toBe('');
    expect(formatLocalTime(undefined)).toBe('');
  });

  it('describes subscription rejections', () => {
    const error = new MoavSubscriptionError('INVALID_REQUEST', 'Rejected.', 'sub-1', [
      { stream: KEY, code: 'UNKNOWN_STREAM', detail: 'unknown' },
    ]);
    expect(describeError(error)).toBe('Rejected. (UNKNOWN_STREAM: unknown)');
    expect(describeError('plain')).toBe('plain');
  });
});
