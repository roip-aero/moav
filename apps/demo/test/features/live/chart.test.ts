import { describe, expect, it } from 'vitest';
import { nearest, segments, silenceLimit, stepTime, valueRange } from '../../../src/features/live/chart';
import type { SegmentOptions } from '../../../src/features/live/chart';
import type { Point } from '../../../src/features/live/window';

const points = (...values: (readonly [number, number | null])[]): Point[] =>
  values.map(([at, y]) => ({ at, y, ref: String(at) }));

const options: SegmentOptions = { gaps: [], maxSilenceMs: undefined, from: 0, to: 1000, columns: 100 };

const times = (lines: ReturnType<typeof segments>): number[][] => lines.map((line) => line.map((v) => v.at));

describe('chart geometry', () => {
  it('breaks the line at a missing value, a recorded gap and silence, never bridging them', () => {
    expect(times(segments(points([0, 1], [100, null], [200, 2]), options))).toEqual([[0], [200]]);
    expect(times(segments(points([0, 1], [100, 2], [200, 3]), { ...options, gaps: [100] }))).toEqual([[0, 100], [200]]);
    expect(times(segments(points([0, 1], [100, 2], [500, 3]), { ...options, maxSilenceMs: 200 }))).toEqual([
      [0, 100],
      [500],
    ]);
  });

  it('keeps the peaks of a dense column and ignores points outside the interval', () => {
    const dense = points(...Array.from({ length: 1000 }, (_, i) => [i, i === 503 ? 99 : 1] as const), [2000, 5]);
    const lines = segments(dense, { ...options, columns: 10 });
    expect(lines).toHaveLength(1);
    expect(lines[0]?.length).toBeLessThanOrEqual(40);
    expect(Math.max(...(lines[0] ?? []).map((v) => v.y))).toBe(99);
  });

  it('derives the silence limit from the descriptor', () => {
    expect(silenceLimit({ staleAfterMs: 5000, expectedIntervalMs: 100 })).toBe(5000);
    expect(silenceLimit({ expectedIntervalMs: 100 })).toBe(300);
    expect(silenceLimit({})).toBeUndefined();
  });

  it('ranges over the values and finds the nearest vertex', () => {
    const lines = segments(points([0, 3], [500, 7]), options);
    expect(valueRange([lines])).toEqual({ min: 3, max: 7 });
    expect(valueRange([])).toEqual({ min: 0, max: 1 });
    expect(valueRange([segments(points([0, 4]), options)])).toEqual({ min: 3, max: 5 });
    expect(nearest(lines, 480, 50)?.y).toBe(7);
    expect(nearest(lines, 250, 50)).toBeUndefined();
  });

  it('steps a keyboard cursor through the times of all series and stops at the ends', () => {
    const lines = [
      [
        { at: 10, y: 1 },
        { at: 30, y: 2 },
      ],
      [{ at: 20, y: 3 }],
    ];
    expect(stepTime(lines, null, 'ArrowLeft')).toBe(30);
    expect(stepTime(lines, 30, 'ArrowLeft')).toBe(20);
    expect(stepTime(lines, 10, 'ArrowLeft')).toBe(10);
    expect(stepTime(lines, 10, 'ArrowRight')).toBe(20);
    expect(stepTime(lines, 20, 'Home')).toBe(10);
    expect(stepTime(lines, 20, 'End')).toBe(30);
    expect(stepTime(lines, 20, 'a')).toBeUndefined();
    expect(stepTime([], null, 'End')).toBeUndefined();
  });
});
