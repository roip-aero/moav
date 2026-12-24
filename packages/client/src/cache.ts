// The optional subscribed cache (sdk.md). It holds the latest eligible observation of streams that have a live
// subscription; it never answers or replaces an authoritative REST read.
import { identity } from './history-validation.js';
import type { ReportKey, ReportObservation, SignalObservation, StreamKey } from './types.js';

export interface CacheOptions {
  /** Largest number of streams kept. The least recently updated stream is evicted first. */
  readonly capacity: number;
}

export type CacheOrigin = 'live' | 'restored' | 'recovered';

export interface CachedObservation<O> {
  readonly observation: O;
  /** `restored`: the gateway restored it from storage. `recovered`: it came from historical recovery. */
  readonly origin: CacheOrigin;
  /** True while disconnected, and after an outage until the value is confirmed or replaced. */
  readonly stale: boolean;
}

/** Read view of one client's subscribed cache. */
export interface SubscribedCache {
  readonly capacity: number;
  readonly size: number;
  getSignal(key: StreamKey): CachedObservation<SignalObservation> | undefined;
  getReport(key: ReportKey): CachedObservation<ReportObservation> | undefined;
}

type Observation = SignalObservation | ReportObservation;
interface Entry {
  readonly observation: Observation;
  readonly origin: CacheOrigin;
  stale: boolean;
  detached?: { count: number };
}

export class ObservationCache implements SubscribedCache {
  /** Map order is update order, which makes eviction deterministic. */
  readonly #entries = new Map<string, Entry>();
  /** The streams each live subscription is interested in. */
  readonly #owners = new Map<object, ReadonlySet<string>>();

  // Count interests per stale entry without retaining disconnected handles or evicted observations.
  readonly #detached = new WeakMap<object, Map<string, { count: number }>>();

  constructor(
    readonly capacity: number,
    private readonly connected: () => boolean,
  ) {
    if (!Number.isSafeInteger(capacity) || capacity < 1) {
      throw new RangeError('cache.capacity must be a positive integer.');
    }
  }

  get size(): number {
    return this.#entries.size;
  }

  getSignal(key: StreamKey): CachedObservation<SignalObservation> | undefined {
    return this.#get(identity(key)) as CachedObservation<SignalObservation> | undefined;
  }

  getReport(key: ReportKey): CachedObservation<ReportObservation> | undefined {
    return this.#get(identity(key)) as CachedObservation<ReportObservation> | undefined;
  }

  #get(key: string): CachedObservation<Observation> | undefined {
    const entry = this.#entries.get(key);
    return entry && { observation: entry.observation, origin: entry.origin, stale: entry.stale || !this.connected() };
  }

  /** Sets (or replaces) one subscription's interests; streams nobody else holds are dropped. */
  own(owner: object, streams: readonly (StreamKey | ReportKey)[]): void {
    const before = this.#owners.get(owner);
    this.#owners.set(owner, new Set(streams.map(identity)));
    if (before) this.#evictUnowned(before);
  }

  release(owner: object): void {
    const keys = this.#owners.get(owner);
    if (keys && this.#owners.delete(owner)) this.#evictUnowned(keys);
  }

  /** The connection that carried this subscription is gone: keep what it delivered, as stale. */
  detach(owner: object): void {
    const keys = this.#owners.get(owner);
    if (!keys) return;
    const held = new Map<string, { count: number }>();
    this.#detached.set(owner, held);
    for (const key of keys) {
      const entry = this.#entries.get(key);
      if (!entry) continue;
      entry.stale = true;
      entry.detached ??= { count: 0 };
      entry.detached.count++;
      held.set(key, entry.detached);
    }
    this.#owners.delete(owner);
  }

  releaseDetached(owner: object): void {
    const held = this.#detached.get(owner);
    if (!held) return;
    this.#detached.delete(owner);
    for (const counter of held.values()) counter.count--;
    this.#evictUnowned(held.keys());
  }

  markStale(): void {
    for (const entry of this.#entries.values()) entry.stale = true;
  }

  /** Recovery proved this subscription's values current. */
  confirm(owner: object): void {
    for (const key of this.#owners.get(owner) ?? []) {
      const entry = this.#entries.get(key);
      if (entry) entry.stale = false;
    }
  }

  write(owner: object, observations: readonly Observation[], recovered: boolean): void {
    const owned = this.#owners.get(owner);
    if (!owned) return;
    for (const observation of observations) {
      if (observation.flags.includes('duplicate') || observation.flags.includes('outOfOrder')) continue;
      const key = identity(observation);
      if (!owned.has(key)) continue;
      const current = this.#entries.get(key);
      if (current && isOlder(observation, current.observation, recovered)) continue;
      const origin = observation.restoredFrom ? 'restored' : recovered ? 'recovered' : 'live';
      this.#entries.delete(key);
      this.#entries.set(key, { observation, origin, stale: false });
      if (this.#entries.size > this.capacity) {
        this.#entries.delete(this.#entries.keys().next().value as string);
      }
    }
  }

  /**
   * An authoritative snapshot says the stream had no value at `boundary`. A value another subscription already
   * delivered from after that boundary stays.
   */
  forget(owner: object, key: StreamKey | ReportKey, gatewaySessionId: string, boundary: bigint): void {
    const id = identity(key);
    const current = this.#entries.get(id)?.observation;
    if (!current || !this.#owners.get(owner)?.has(id)) return;
    if (current.gatewaySessionId !== gatewaySessionId || BigInt(current.ingestionSequence) <= boundary) {
      this.#entries.delete(id);
    }
  }

  clear(): void {
    this.#entries.clear();
    this.#owners.clear();
  }

  #evictUnowned(keys: Iterable<string>): void {
    for (const key of keys) {
      if (this.#entries.get(key)?.detached?.count) continue;
      if (![...this.#owners.values()].some((owned) => owned.has(key))) this.#entries.delete(key);
    }
  }
}

/** Ingestion order within one gateway session; across sessions only recovery can deliver something older. */
function isOlder(next: Observation, current: Observation, recovered: boolean): boolean {
  if (next.gatewaySessionId === current.gatewaySessionId) {
    return BigInt(next.ingestionSequence) < BigInt(current.ingestionSequence);
  }
  return recovered && Date.parse(next.receivedTimestamp) < Date.parse(current.receivedTimestamp);
}
