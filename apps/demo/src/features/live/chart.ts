// Geometry of the live charts. A line never crosses a gap: it is cut into segments, never interpolated.
import type { Point } from './window';

export interface Vertex {
  readonly at: number;
  readonly y: number;
}

export interface SegmentOptions {
  /** Times after which the line is cut. */
  readonly gaps: readonly number[];
  /** Silence longer than this cuts the line; `undefined` when the stream declares no production interval. */
  readonly maxSilenceMs: number | undefined;
  readonly from: number;
  readonly to: number;
  /** Horizontal resolution: a column keeps its first, lowest, highest and last value. */
  readonly columns: number;
}

/** Nominal production interval multiples that count as silence when only the interval is declared. */
const SILENCE_INTERVALS = 3;

export function silenceLimit(descriptor: {
  readonly staleAfterMs?: number;
  readonly expectedIntervalMs?: number;
}): number | undefined {
  if (descriptor.staleAfterMs !== undefined) {
    return descriptor.staleAfterMs;
  }
  return descriptor.expectedIntervalMs === undefined ? undefined : descriptor.expectedIntervalMs * SILENCE_INTERVALS;
}

export function segments(points: readonly Point[], options: SegmentOptions): Vertex[][] {
  const { from, to, columns, maxSilenceMs } = options;
  const gaps = [...options.gaps].sort((a, b) => a - b);
  const width = Math.max(to - from, 1) / columns;
  const result: Vertex[][] = [];
  let segment: Vertex[] = [];
  let column: Vertex[] = [];
  let columnIndex = -1;
  let nextGap = 0;
  let previous: number | undefined;

  const flushColumn = (): void => {
    if (column.length <= 2) {
      segment.push(...column);
    } else {
      let low = column[0] as Vertex;
      let high = low;
      for (const vertex of column) {
        if (vertex.y < low.y) low = vertex;
        if (vertex.y > high.y) high = vertex;
      }
      const kept = new Set([column[0] as Vertex, low, high, column[column.length - 1] as Vertex]);
      segment.push(...column.filter((vertex) => kept.has(vertex)));
    }
    column = [];
  };
  const cut = (): void => {
    flushColumn();
    if (segment.length) {
      result.push(segment);
      segment = [];
    }
  };

  for (const point of points) {
    if (point.at < from || point.at > to) {
      continue;
    }
    let crossed = false;
    while (nextGap < gaps.length && (gaps[nextGap] as number) < point.at) {
      crossed ||= previous !== undefined && (gaps[nextGap] as number) >= previous;
      nextGap++;
    }
    if (crossed || (previous !== undefined && maxSilenceMs !== undefined && point.at - previous > maxSilenceMs)) {
      cut();
    }
    previous = point.at;
    if (point.y === null) {
      cut();
      continue;
    }
    const index = Math.floor((point.at - from) / width);
    if (index !== columnIndex) {
      flushColumn();
      columnIndex = index;
    }
    column.push({ at: point.at, y: point.y });
  }
  cut();
  return result;
}

/** Value range of all segments, widened so that a constant line is drawn in the middle. */
export function valueRange(series: readonly (readonly (readonly Vertex[])[])[]): { min: number; max: number } {
  let min = Infinity;
  let max = -Infinity;
  for (const lines of series) {
    for (const line of lines) {
      for (const { y } of line) {
        min = Math.min(min, y);
        max = Math.max(max, y);
      }
    }
  }
  if (min > max) {
    return { min: 0, max: 1 };
  }
  return min === max ? { min: min - 1, max: max + 1 } : { min, max };
}

/**
 * Where a key moves the keyboard cursor, which stands at `at` (or nowhere yet): arrows go to the previous or next time
 * that has a value, Home and End to the first and last. `undefined` for other keys and for an empty chart.
 */
export function stepTime(lines: readonly (readonly Vertex[])[], at: number | null, key: string): number | undefined {
  const times = lines.flatMap((line) => line.map((v) => v.at)).sort((a, b) => a - b);
  const first = times[0];
  const last = times.at(-1);
  switch (key) {
    case 'Home':
      return first;
    case 'End':
      return last;
    case 'ArrowLeft':
      return at === null ? last : (times.filter((t) => t < at).at(-1) ?? first);
    case 'ArrowRight':
      return at === null ? last : (times.find((t) => t > at) ?? last);
    default:
      return undefined;
  }
}

/** The vertex closest in time to `at`, or `undefined` when nothing is within `tolerance`. */
export function nearest(lines: readonly (readonly Vertex[])[], at: number, tolerance: number): Vertex | undefined {
  let best: Vertex | undefined;
  for (const line of lines) {
    for (const vertex of line) {
      if (Math.abs(vertex.at - at) <= tolerance && (!best || Math.abs(vertex.at - at) < Math.abs(best.at - at))) {
        best = vertex;
      }
    }
  }
  return best;
}
