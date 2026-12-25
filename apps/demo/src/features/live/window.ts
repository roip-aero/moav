// The application-owned live window (sdk.md "Reference consumers"): bounded by age, per stream and in total. Not
// reactive on purpose; the store publishes what it needs from here at a throttled rate.

export interface WindowLimits {
  readonly durationMs: number;
  readonly perStream: number;
  readonly total: number;
}

export const WINDOW_LIMITS: WindowLimits = { durationMs: 5 * 60_000, perStream: 20_000, total: 200_000 };

export interface Point {
  /** Gateway receipt time in epoch milliseconds. */
  readonly at: number;
  /** Occurrence reference; an occurrence delivered twice (snapshot, backfill overlap) is kept once. */
  readonly ref: string;
  /** Plottable value, or `null` when there is nothing to draw (null, absent, invalid or non-finite). */
  readonly y: number | null;
}

/** A queue with cheap removal from the front. */
class Series {
  private items: Point[] = [];
  private head = 0;
  /** Observations dropped because of a count limit (never because of age). */
  truncated = 0;
  /** Time of the newest of them; once it has left the window, the window holds all it should. */
  truncatedAt = -Infinity;
  /** Occurrences that are not drawn (duplicate or late), with their times. */
  readonly skipped = new Map<string, number>();
  /** Times after which the line must not continue into the next point. */
  gaps: number[] = [];

  get size(): number {
    return this.items.length - this.head;
  }

  get first(): Point | undefined {
    return this.items[this.head];
  }

  get last(): Point | undefined {
    return this.size ? this.items[this.items.length - 1] : undefined;
  }

  points(): readonly Point[] {
    this.compact(0);
    return this.items;
  }

  /** Inserts in time order. Returns false for an occurrence that is already held. */
  insert(point: Point): boolean {
    const last = this.last;
    let index = this.items.length;
    if (last && point.at <= last.at) {
      let low = this.head;
      while (low < index) {
        const middle = (low + index) >> 1;
        if ((this.items[middle] as Point).at <= point.at) {
          low = middle + 1;
        } else {
          index = middle;
        }
      }
      for (let i = index - 1; i >= this.head && (this.items[i] as Point).at === point.at; i--) {
        if ((this.items[i] as Point).ref === point.ref) {
          return false;
        }
      }
    }
    if (index === this.items.length) {
      this.items.push(point);
    } else {
      this.items.splice(index, 0, point);
    }
    return true;
  }

  shift(): void {
    this.head++;
    this.compact(1024);
  }

  private compact(slack: number): void {
    if (this.head > slack && (slack === 0 || this.head * 2 > this.items.length)) {
      this.items = this.items.slice(this.head);
      this.head = 0;
    }
  }
}

export class LiveWindow {
  private readonly series = new Map<string, Series>();
  private count = 0;

  constructor(private readonly limits: WindowLimits = WINDOW_LIMITS) {}

  get total(): number {
    return this.count;
  }

  private seriesOf(id: string): Series {
    let series = this.series.get(id);
    if (!series) {
      series = new Series();
      this.series.set(id, series);
    }
    return series;
  }

  /** Counts an occurrence that is not drawn, for as long as it falls into the window. */
  skip(id: string, ref: string, at: number): void {
    const { skipped } = this.seriesOf(id);
    if (skipped.size < this.limits.perStream) skipped.set(ref, at);
  }

  skippedCount(id: string): number {
    return this.series.get(id)?.skipped.size ?? 0;
  }

  add(id: string, point: Point): void {
    const series = this.seriesOf(id);
    if (!series.insert(point)) {
      return;
    }
    this.count++;
    if (series.size > this.limits.perStream) {
      this.truncate(series);
    }
    if (this.count > this.limits.total) {
      // Drop the oldest observation of the whole window.
      let oldest = series;
      for (const other of this.series.values()) {
        if (other.first && (!oldest.first || other.first.at < oldest.first.at)) {
          oldest = other;
        }
      }
      this.truncate(oldest);
    }
  }

  /** Records that observations may be missing after the newest point currently held. */
  markGap(id: string, at: number): void {
    this.series.get(id)?.gaps.push(at);
  }

  /** Removes everything older than the window at `now`. */
  prune(now: number): void {
    const cutoff = now - this.limits.durationMs;
    for (const series of this.series.values()) {
      while (series.first && series.first.at < cutoff) {
        series.shift();
        this.count--;
      }
      series.gaps = series.gaps.filter((at) => at >= cutoff);
      if (series.truncatedAt < cutoff) series.truncated = 0;
      for (const [ref, at] of series.skipped) {
        if (at < cutoff) series.skipped.delete(ref);
      }
    }
  }

  remove(id: string): void {
    this.count -= this.series.get(id)?.size ?? 0;
    this.series.delete(id);
  }

  clear(): void {
    this.series.clear();
    this.count = 0;
  }

  points(id: string): readonly Point[] {
    return this.series.get(id)?.points() ?? [];
  }

  gaps(id: string): readonly number[] {
    return this.series.get(id)?.gaps ?? [];
  }

  lastTime(id: string): number | undefined {
    return this.series.get(id)?.last?.at;
  }

  truncated(id: string): number {
    return this.series.get(id)?.truncated ?? 0;
  }

  /** Time of the oldest observation held by any stream. */
  earliest(): number | undefined {
    let earliest: number | undefined;
    for (const series of this.series.values()) {
      const at = series.first?.at;
      if (at !== undefined && (earliest === undefined || at < earliest)) {
        earliest = at;
      }
    }
    return earliest;
  }

  private truncate(series: Series): void {
    series.truncatedAt = Math.max(series.truncatedAt, series.first?.at ?? -Infinity);
    series.shift();
    series.truncated++;
    this.count--;
  }
}
