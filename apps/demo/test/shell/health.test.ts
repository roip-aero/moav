import type { SystemHealth } from '@moav/client';
import { describe, expect, it } from 'vitest';
import { degradation, healthSummary } from '../../src/shell/health';

const source = (providerId: string, connectivity: string, activity: string) => ({
  providerId,
  connectivity,
  activity,
  changedAt: '2026-01-01T00:00:00Z',
});

const HEALTH: SystemHealth = {
  status: 'degraded',
  components: { provider: 'degraded', history: 'healthy', requests: 'degraded' },
  sources: [
    source('p.one', 'connected', 'active'),
    source('p.two', 'disconnected', 'unknown'),
    source('p.three', 'connected', 'silent'),
    source('p.four', 'connected', 'paused'),
  ],
};

describe('health summary', () => {
  it('counts the working sources', () => {
    expect(healthSummary(null)).toBe('health unknown');
    expect(healthSummary(HEALTH)).toBe('degraded · 2/4 sources');
    expect(healthSummary({ ...HEALTH, sources: [] })).toBe('degraded');
  });

  it('names only the affected sources and components', () => {
    expect(degradation(HEALTH)).toBe(
      'System degraded: p.two (unavailable), p.three (silent (unexpected)), requests (degraded)',
    );
    expect(degradation({ ...HEALTH, status: 'healthy' })).toBeNull();
    expect(degradation(null)).toBeNull();
  });

  it('names a source as its card does: by display name and state', () => {
    const health = { ...HEALTH, sources: [source('p.two', 'reconnecting', 'unavailable')] };
    expect(degradation(health, [{ providerId: 'p.two', displayName: 'Source two' }])).toBe(
      'System degraded: Source two (interrupted), requests (degraded)',
    );
  });
});
