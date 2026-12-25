import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { LiveWindow, WINDOW_LIMITS } from '../../../src/features/live/window';

const add = (window: LiveWindow, id: string, at: number, ref = `${id}-${at}`): void =>
  window.add(id, { at, ref, y: at });

describe('live window', () => {
  beforeEach(() => {
    vi.useFakeTimers({ now: 1_000_000 });
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('declares the documented limits', () => {
    expect(WINDOW_LIMITS).toEqual({ durationMs: 300_000, perStream: 20_000, total: 200_000 });
  });

  it('keeps five minutes', () => {
    const window = new LiveWindow();
    const first = Date.now();
    add(window, 'a', first);
    vi.advanceTimersByTime(WINDOW_LIMITS.durationMs);
    window.prune(Date.now());
    expect(window.total).toBe(1);
    add(window, 'a', Date.now());
    vi.advanceTimersByTime(1);
    window.prune(Date.now());
    expect(window.points('a').map((p) => p.at)).toEqual([first + WINDOW_LIMITS.durationMs]);
    expect(window.total).toBe(1);
    // Expiry is the definition of the window, not a truncation.
    expect(window.truncated('a')).toBe(0);
  });

  it('keeps 20,000 observations per stream and counts what it dropped', () => {
    const window = new LiveWindow();
    for (let i = 0; i < WINDOW_LIMITS.perStream + 3; i++) {
      add(window, 'a', i);
    }
    expect(window.points('a')).toHaveLength(WINDOW_LIMITS.perStream);
    expect(window.points('a')[0]?.at).toBe(3);
    expect(window.total).toBe(WINDOW_LIMITS.perStream);
    expect(window.truncated('a')).toBe(3);
  });

  it('keeps 200,000 observations in total, dropping the oldest', () => {
    const window = new LiveWindow();
    for (let i = 0; i < 10_000; i++) add(window, 's0', i);
    for (let stream = 1; stream < 20; stream++) {
      for (let i = 0; i < 10_000; i++) add(window, `s${stream}`, 100_000 + i);
    }
    expect(window.total).toBe(WINDOW_LIMITS.total);
    add(window, 's19', 200_000);
    add(window, 's19', 200_001);
    expect(window.total).toBe(WINDOW_LIMITS.total);
    expect(window.truncated('s0')).toBe(2);
    expect(window.points('s0')).toHaveLength(9_998);
    expect(window.truncated('s19')).toBe(0);
  });

  it('keeps time order, holds an occurrence once and releases a stream', () => {
    const window = new LiveWindow();
    add(window, 'a', 30);
    add(window, 'a', 10);
    add(window, 'a', 20);
    add(window, 'a', 20);
    add(window, 'a', 30);
    expect(window.points('a').map((p) => p.at)).toEqual([10, 20, 30]);
    expect(window.total).toBe(3);
    expect(window.earliest()).toBe(10);
    window.markGap('a', 20);
    window.prune(25 + WINDOW_LIMITS.durationMs);
    expect(window.gaps('a')).toEqual([]);
    expect(window.total).toBe(1);
    window.remove('a');
    expect(window.total).toBe(0);
    expect(window.earliest()).toBeUndefined();
  });

  it('stops reporting truncation once the discarded observations are older than the window', () => {
    const window = new LiveWindow({ durationMs: 100, perStream: 2, total: 10 });
    for (const at of [10, 20, 30]) add(window, 'a', at);
    window.prune(105);
    expect(window.truncated('a')).toBe(1);
    window.prune(111);
    expect(window.truncated('a')).toBe(0);
  });
});
