import type { SubscribeSignalsOptions, SubscribeReportsOptions } from './client.js';
import type { ObservationCache } from './cache.js';
import type { SubscriptionGuard, TypedReportObservation, TypedSignalObservation } from './typed.js';
import type { ReportBatch, ReportKey, ReportObservation, CurrentReportState, HistoryPosition } from './types.js';
import { identity as selectionKey } from './history-validation.js';
import { Reader } from './validate.js';
import { raceAbort } from './abort.js';
import { MoavDeliveryGapError, MoavProtocolError, MoavSubscriptionError } from './errors.js';
import { subscriptionContext, type MoavLogger } from './logger.js';
import type {
  CurrentSignalState,
  DeliveryGap,
  SignalBatch,
  SignalObservation,
  SnapshotChunk,
  SnapshotComplete,
  SubscriptionAck,
} from './types.js';
import {
  eventIdentity,
  validateSignalBatch,
  validateSnapshotChunk,
  validateSnapshotComplete,
  validateDeliveryGap,
  validateSubscriptionAck,
} from './validate.js';

type Envelope = ReturnType<typeof eventIdentity>;
type EventKind = 'ReportBatch' | 'SignalBatch' | 'Snapshot' | 'SnapshotComplete' | 'DeliveryGap';
interface PreAckEvent {
  readonly kind: EventKind;
  readonly identity: Envelope;
  readonly payload: unknown;
}

const noop = (): void => undefined;

/**
 * Extra events a handle may stage before its acknowledgement, on top of `bufferCapacity`. The gateway acknowledges
 * before it sends data, so only a misbehaving gateway reaches this bound; the handle then faults with
 * `BUFFER_OVERFLOW`.
 */
export const STAGING_SLACK = 1024;

/**
 * Checks an observation's value representation against its signal descriptor. Returns true when the descriptor was
 * known and the value matched, false when no descriptor was available (validated structurally only); throws
 * `MoavProtocolError` on a mismatch. Supplied by the owning client.
 */
export type ObservationInspector = (observation: SignalObservation, context: string, path: string) => boolean;

/** True when an acknowledgement confirms another with the same subscription, session, generation and revision. */
export function sameAcknowledgement(a: SubscriptionAck, b: SubscriptionAck): boolean {
  return (
    a.subscriptionId === b.subscriptionId &&
    a.gatewaySessionId === b.gatewaySessionId &&
    a.generation === b.generation &&
    a.revision === b.revision &&
    a.accepted === b.accepted &&
    a.effective?.delivery === b.effective?.delivery &&
    a.effective?.qualityPolicy === b.effective?.qualityPolicy &&
    a.effective?.intervalMs === b.effective?.intervalMs &&
    a.effective?.includeSnapshot === b.effective?.includeSnapshot
  );
}

export type SubscriptionState =
  'pending' | 'initializing' | 'live' | 'recovering' | 'interrupted' | 'closed' | 'faulted';

/**
 * What happens when the handle's batch buffer is full:
 * - `dropOldest` (default): the oldest buffered batch is discarded and `droppedBatches` is incremented. The consumer can
 *   also see the gap through `batchSequence`.
 * - `fault`: the handle becomes `faulted`, the gateway subscription is released, and iteration throws a
 *   `MoavSubscriptionError` with code `BUFFER_OVERFLOW`.
 */
export type OverflowPolicy = 'dropOldest' | 'fault';

/** Default per-handle buffer capacity, in batches. */
export const DEFAULT_BUFFER_CAPACITY = 1024;

export interface SubscriptionCloseInfo {
  readonly state: 'closed' | 'interrupted' | 'faulted';
  /** Why the handle ended, when it was not a deliberate unsubscribe/dispose. */
  readonly error?: Error;
}

export type BatchCallback = (batch: SignalBatch) => void;
export type ErrorCallback = (error: Error) => void;

/**
 * A live signal subscription. Consume batches with `onBatch` callbacks, with `for await (const batch of handle)`,
 * or both. Batches are buffered (bounded, see `bufferCapacity`/`OverflowPolicy`) while an async iterator is active or
 * while no consumer is attached yet; the first callback registered receives the backlog.
 */
export type SignalSubscription = Subscription<SignalBatch, CurrentSignalState, SubscribeSignalsOptions>;
export type ReportSubscription = Subscription<ReportBatch, CurrentReportState, SubscribeReportsOptions>;

/** A signal subscription whose values passed a typed contract before delivery. */
export type TypedSignalSubscription<T> = Subscription<
  Omit<SignalBatch, 'observations'> & { readonly observations: readonly TypedSignalObservation<T>[] },
  Omit<CurrentSignalState, 'latest' | 'lastValid'> & {
    readonly latest?: TypedSignalObservation<T>;
    readonly lastValid?: TypedSignalObservation<T>;
  },
  SubscribeSignalsOptions
>;
/** A report subscription whose payloads passed schema and typed validation before delivery. */
export type TypedReportSubscription<T> = Subscription<
  Omit<ReportBatch, 'observations'> & { readonly observations: readonly TypedReportObservation<T>[] },
  ReportKey & { readonly latest?: TypedReportObservation<T> },
  SubscribeReportsOptions
>;

export interface Subscription<B, S, O> extends AsyncIterable<B> {
  update(
    options: Omit<O, 'subscriptionId' | 'recovery' | 'overflowPolicy' | 'bufferCapacity'>,
  ): Promise<SubscriptionAck>;
  readonly checkpoint: HistoryPosition | undefined;
  readonly recoveryError: Error | undefined;
  readonly recoveries: number;
  readonly subscriptionId: string;
  /** The accepted acknowledgement. */
  readonly ack: SubscriptionAck;
  readonly state: SubscriptionState;
  /**
   * Current state captured at the snapshot boundary, resolved at `SnapshotComplete`. Resolves to `[]` when the
   * subscription was created with `includeSnapshot: false`. Rejects if the handle ends before the snapshot completes.
   */
  readonly snapshot: Promise<readonly S[]>;
  /** Resolves once the handle reaches a terminal state. Never rejects. */
  readonly closed: Promise<SubscriptionCloseInfo>;
  /** Maximum number of buffered batches. */
  readonly bufferCapacity: number;
  readonly overflowPolicy: OverflowPolicy;
  /** Batches currently buffered for iteration. */
  readonly bufferedBatches: number;
  /** Batches discarded by the `dropOldest` overflow policy. */
  readonly droppedBatches: number;
  /** Number of times `batchSequence` did not increase by exactly one (gateway or client loss). */
  readonly discontinuities: number;
  /** `DeliveryGap` events received from the gateway (a closing gap also ends the handle). */
  readonly deliveryGaps: readonly DeliveryGap[];
  /**
   * Envelopes dropped because their gateway session, connection generation or subscription revision did not match the
   * acknowledgement (stale or foreign events). They never change the handle.
   */
  readonly staleEnvelopes: number;
  /**
   * Observations whose signal descriptor was not available (no cached catalog, another catalog revision, or a signal
   * missing from it), so their value was validated structurally only.
   */
  readonly unverifiedObservations: number;
  /** Registers a callback for every subsequent batch. Returns a function that removes it. */
  onBatch(callback: (batch: B) => void): () => void;
  /**
   * Registers a callback invoked once when the handle ends abnormally: `MoavDeliveryGapError` (code `DELIVERY_GAP`,
   * resubscribe), `MoavSubscriptionError` `BUFFER_OVERFLOW`, or `MoavConnectionError` (connection interrupted). Not
   * called for `unsubscribe()`, `dispose()` or `disconnect()`. Returns a function that removes it.
   */
  onError(callback: ErrorCallback): () => void;
  /**
   * Releases the gateway subscription and resolves once the gateway confirmed the removal (`Unsubscribe` answered) or
   * the connection that owned it is gone. If the `Unsubscribe` invocation fails on a healthy connection, the removal
   * cannot be confirmed: the client stops the real-time connection (the gateway then drops every subscription of that
   * connection, and other handles end as `interrupted`) and this promise rejects with `MoavConnectionError`.
   * Idempotent; concurrent and later calls share the same outcome.
   */
  unsubscribe(options?: { signal?: AbortSignal | undefined }): Promise<void>;
  /** Same as `unsubscribe()`. */
  dispose(): Promise<void>;
}

/** Releases the gateway-side registration of a handle; supplied by the owning client. */
export type ReleaseSubscription = (handle: SubscriptionHandle) => Promise<void>;

type LiveBatch = SignalBatch | ReportBatch;
type LiveState = CurrentReportState | CurrentSignalState;
type LiveCallback = (batch: LiveBatch) => void;
export type Selection = SubscribeSignalsOptions | SubscribeReportsOptions;
interface Waiter {
  readonly owner: IteratorState;
  resolve(result: IteratorResult<LiveBatch>): void;
  reject(error: unknown): void;
}

/** Per-iterator bookkeeping: a finished iterator never reads the queue or touches another iterator's read again. */
interface IteratorState {
  done: boolean;
  /** The terminal error was already thrown to this iterator. */
  errorReported: boolean;
}

/** A buffered batch with its local arrival index (used to never hand callbacks a batch twice or out of order). */
interface Entry {
  readonly index: number;
  readonly batch: LiveBatch;
}

const DONE: IteratorResult<LiveBatch> = { done: true, value: undefined };

/** Internal implementation of {@link SignalSubscription}, driven by the client's event router. */
export class SubscriptionHandle {
  wireId: string;
  readonly subscriptionId: string;
  readonly bufferCapacity: number;
  readonly overflowPolicy: OverflowPolicy;
  snapshot!: Promise<readonly LiveState[]>;
  readonly closed: Promise<SubscriptionCloseInfo>;

  #ack: SubscriptionAck | undefined;
  #state: SubscriptionState = 'pending';
  #closeError: Error | undefined;
  #includeSnapshot: boolean;
  readonly #release: ReleaseSubscription;
  readonly #logger: MoavLogger | undefined;
  /**
   * Iterator backlog, and the backlog for the first consumer while none is attached. Entries already handed to
   * callbacks may remain here for an iterator; `#callbackCursor` keeps them from ever reaching callbacks again.
   */
  readonly #queue: Entry[] = [];
  #nextIndex = 0;
  /** Arrival index of the newest batch handed to callbacks (-1: none). */
  #callbackCursor = -1;
  /** The active iterator, if any; only it may own `#waiter`. */
  #iterator: IteratorState | undefined;
  /** boundarySequence of the first snapshot chunk; later chunks and SnapshotComplete must match it. */
  #snapshotBoundary: string | undefined;
  readonly #callbacks = new Set<LiveCallback>();
  readonly #errorCallbacks = new Set<ErrorCallback>();
  readonly #gaps: DeliveryGap[] = [];
  readonly #snapshotStates = new Map<string, LiveState>();
  #snapshotDone = false;
  readonly #pendingLive: LiveBatch[] = [];
  #flushingSnapshot = false;
  #pendingEnd: (() => void) | undefined;
  #resolveSnapshot!: (states: readonly LiveState[]) => void;
  #rejectSnapshot!: (error: unknown) => void;
  #resolveClosed!: (info: SubscriptionCloseInfo) => void;
  #waiter: Waiter | undefined;
  #dropped = 0;
  #discontinuities = 0;
  #lastSequence = 0n;
  #releasing: Promise<void> | undefined;
  /** Set once someone owns releasing the gateway registration (or the gateway/connection already released it). */
  #releaseClaimed = false;
  /** Batches waiting for serialized callback delivery. */
  readonly #outbox: (Entry & { shared: boolean })[] = [];
  #draining = false;
  #drainScheduled = false;
  #expectedSession: string | undefined;
  #stale = 0;
  /**
   * Batches, Snapshot, SnapshotComplete and DeliveryGap events staged until the acknowledgement reveals
   * generation/revision. Separate from the delivery buffer: the overflow policy applies only to matching batches, on
   * activation.
   */
  readonly #preAck: PreAckEvent[] = [];
  /** Identities of the requested streams; nested observations must belong to one of them. */
  #streams: ReadonlySet<string>;
  #expectedSnapshot: ReadonlySet<string>;
  #deferredGap: DeliveryGap | undefined;
  readonly #inspect: ObservationInspector;
  #unverified = 0;
  #closedByGateway = false;

  constructor(options: {
    wireId: string;
    subscriptionId: string;
    includeSnapshot: boolean;
    bufferCapacity: number;
    overflowPolicy: OverflowPolicy;
    release: ReleaseSubscription;
    logger: MoavLogger | undefined;
    /** Gateway session of the connection; envelopes from another session are dropped. */
    gatewaySessionId?: string | undefined;
    /** Requested stream keys. */
    selection: Selection;
    reports: boolean;
    update: (h: SubscriptionHandle, o: Selection) => Promise<SubscriptionAck>;
    /** Value-representation check; defaults to structural validation only. */
    inspect?: ObservationInspector | undefined;
    cache?: ObservationCache | undefined;
    guard?: SubscriptionGuard | undefined;
  }) {
    if (!Number.isInteger(options.bufferCapacity) || options.bufferCapacity < 1) {
      throw new RangeError('bufferCapacity must be a positive integer.');
    }
    this.wireId = options.wireId;
    this.subscriptionId = options.subscriptionId;
    this.bufferCapacity = options.bufferCapacity;
    this.overflowPolicy = options.overflowPolicy;
    this.#includeSnapshot = options.includeSnapshot;
    this.#release = options.release;
    this.#logger = options.logger;
    this.#expectedSession = options.gatewaySessionId;
    this.selection = options.selection;
    this.reports = options.reports;
    this.update = (o) => options.update(this, o);
    this.#streams = new Set(this.selection.streams.map(selectionKey));
    this.#expectedSnapshot = this.#streams;
    this.#inspect = options.inspect ?? (() => false);
    this.guard = options.guard;
    this.#cache = options.cache;
    this.#cache?.own(this, this.selection.streams);
    this.#newSnapshot();
    this.closed = new Promise<SubscriptionCloseInfo>((resolve) => {
      this.#resolveClosed = resolve;
    });
  }

  #newSnapshot() {
    this.snapshot = new Promise<readonly LiveState[]>((resolve, reject) => {
      this.#resolveSnapshot = resolve;
      this.#rejectSnapshot = reject;
    });
    // Observed here so an unconsumed snapshot rejection never becomes an unhandled rejection.
    this.snapshot.catch(() => undefined);
    if (!this.#includeSnapshot) {
      this.#snapshotDone = true;
      this.#resolveSnapshot([]);
    }
  }
  readonly reports: boolean;
  readonly guard: SubscriptionGuard | undefined;
  readonly #cache: ObservationCache | undefined;
  readonly update: (o: Selection) => Promise<SubscriptionAck>;
  selection: Selection;
  replacing: Selection | undefined;
  established = false;
  checkpoint: HistoryPosition | undefined;
  // A failed scan can establish a new baseline only after a full snapshot.
  snapshotCheckpoint: HistoryPosition | undefined;
  recoveryError: Error | undefined;
  recoveries = 0;
  interruptedAt = 0;
  /** Gateway receipt time of the newest observation delivered under historical backfill. */
  newestReceipt: number | undefined;
  controller = new AbortController();
  #backfill = false;
  #overlap: LiveBatch[] = [];
  #seen = new Map<string, number>();
  #ended = false;
  interrupt() {
    if (this.isTerminal) return;
    this.controller.abort();
    this.replacing = undefined;
    this.#deferredGap = undefined;
    this.#state = 'interrupted';
    this.interruptedAt ||= Date.now();
    this.#overlap = [];
    this.#pendingLive.length = 0;
    this.#preAck.length = 0;
    this.#snapshotStates.clear();
  }
  resume(wire: string, session: string, includeSnapshot: boolean, backfill: boolean) {
    this.snapshotCheckpoint = undefined;
    this.controller = new AbortController();
    this.wireId = wire;
    this.#expectedSession = session;
    this.#ack = undefined;
    this.#state = 'recovering';
    this.#backfill = backfill;
    this.#reset(includeSnapshot);
  }
  resetForSnapshot(wire: string) {
    this.#overlap = [];
    this.#seen.clear();
    this.newestReceipt = undefined;
    this.wireId = wire;
    this.#ack = undefined;
    this.#backfill = false;
    this.#reset(true);
  }
  #reset(snapshot: boolean, previous?: ReadonlySet<string>) {
    this.#expectedSnapshot = previous ? new Set([...this.#streams].filter((key) => !previous.has(key))) : this.#streams;
    this.#includeSnapshot = snapshot;
    this.#lastSequence = 0n;
    this.#snapshotBoundary = undefined;
    this.#snapshotStates.clear();
    this.#pendingLive.length = 0;
    this.#flushingSnapshot = false;
    if (this.#snapshotDone) {
      this.#snapshotDone = false;
      this.#newSnapshot();
    } else if (!snapshot) {
      this.#snapshotDone = true;
      this.#resolveSnapshot([]);
    }
  }
  #unique(batch: LiveBatch): LiveBatch {
    // Live identities are only needed while a subsequent backfill could replay them.
    // Freeze expiration during the scan so the buffered overlap remains covered.
    const policy = this.selection.recovery;
    const now = Date.now();
    if (!this.#backfill && typeof policy === 'object') {
      for (const [key, at] of this.#seen) {
        if (at >= now - policy.durationMs) break;
        this.#seen.delete(key);
      }
    }
    const observations = batch.observations.filter((o) => {
      const key = JSON.stringify([o.observationRef, 'signalId' in o ? o.signalId : null]);
      if (this.#seen.has(key)) return false;
      if (this.#seen.size >= 100000)
        throw new MoavSubscriptionError('BUFFER_OVERFLOW', 'Recovery identity buffer exhausted', this.subscriptionId);
      this.#seen.set(key, now);
      const received = Date.parse(o.receivedTimestamp);
      if (received > (this.newestReceipt ?? 0)) this.newestReceipt = received;
      return true;
    });
    return { ...batch, observations } as LiveBatch;
  }
  recovered(observations: readonly SignalObservation[] | readonly ReportObservation[], position: HistoryPosition) {
    let accepted = false;
    this.#guard(() => {
      for (const observation of observations) this.guard?.accept(observation);
      accepted = true;
    });
    if (!accepted) return;
    const ack = this.ack;
    const batch = this.#unique({
      gatewaySessionId: ack.gatewaySessionId,
      generation: ack.generation,
      subscriptionId: this.subscriptionId,
      subscriptionRevision: ack.revision,
      batchSequence: '0',
      recovered: true,
      position,
      observations,
    } as LiveBatch);
    if (batch.observations.length) this.#deliver(batch);
  }
  finishRecovery() {
    while (this.#overlap.length && !this.isTerminal) {
      const next = this.#overlap.shift();
      if (!next) break;
      const drops = this.droppedBatches;
      const batch = this.#unique(next);
      if (batch.observations.length) this.#deliver(batch);
      if (this.droppedBatches !== drops)
        this.fault(
          new MoavSubscriptionError('BUFFER_OVERFLOW', 'Lost live observations during handoff', this.subscriptionId),
        );
    }
    if (this.#backfill) this.snapshotCheckpoint = undefined;
    const backfilled = this.#backfill;
    this.#backfill = false;
    if (!this.isTerminal) {
      if (backfilled) this.#cache?.confirm(this);
      this.interruptedAt = 0;
      this.recoveries++;
      if (this.#snapshotDone) this.#state = 'live';
    }
  }
  get ack(): SubscriptionAck {
    if (!this.#ack) {
      throw new Error('The subscription has not been acknowledged yet.');
    }
    return this.#ack;
  }

  get state(): SubscriptionState {
    return this.#state;
  }

  get bufferedBatches(): number {
    return this.#queue.length;
  }

  get droppedBatches(): number {
    return this.#dropped;
  }

  get discontinuities(): number {
    return this.#discontinuities;
  }

  get deliveryGaps(): readonly DeliveryGap[] {
    return [...this.#gaps];
  }

  get staleEnvelopes(): number {
    return this.#stale;
  }

  get unverifiedObservations(): number {
    return this.#unverified;
  }

  /** True once the accepted `SubscriptionAck` event arrived. */
  get isAcknowledged(): boolean {
    return this.#ack !== undefined;
  }

  /** True once a closing `DeliveryGap` of this subscription's identity ended it (the gateway already released it). */
  get closedByGateway(): boolean {
    return this.#closedByGateway;
  }

  /** True once the handle reached `closed`, `interrupted` or `faulted`. */
  get isTerminal(): boolean {
    return this.#ended;
  }

  /** The error that ended the handle, if any. */
  get closeError(): Error | undefined {
    return this.#closeError;
  }

  /**
   * Claims responsibility for the gateway-side release. Returns true exactly once; every path that would send
   * `Unsubscribe` (or knows the gateway already released the subscription) claims first, so release happens at most once.
   */
  claimRelease(): boolean {
    if (this.#releaseClaimed) {
      return false;
    }
    this.#releaseClaimed = true;
    return true;
  }

  /**
   * Ends the handle as `faulted` because of a local failure (buffer overflow, protocol violation). When the gateway has
   * accepted the subscription, the release is claimed and started before any callback runs, so an `onError` callback
   * that disposes the handle synchronously shares the same single release.
   */
  fault(error: Error): void {
    if (this.isTerminal) {
      return;
    }
    if (this.#backfill) this.recoveryError = error;
    if (this.#ack !== undefined) {
      this.#startRelease();
    }
    this.terminate('faulted', error);
  }

  /**
   * Claims and starts the gateway release. The original promise is kept, so `unsubscribe()`/`dispose()` report a
   * failed release; a separate no-op observer keeps an unobserved failure from becoming an unhandled rejection.
   */
  #startRelease(): void {
    if (!this.claimRelease()) {
      return;
    }
    const release = this.#release(this);
    release.catch(noop);
    this.#releasing ??= release;
  }

  // ---- Router input -------------------------------------------------------------------------------------------------

  /**
   * `SubscriptionAck` event. The first accepted acknowledgement of the expected gateway session activates the handle;
   * a repeat with the same identity is ignored and any other one is dropped as stale.
   */
  #handleAckEvent(ack: SubscriptionAck): void {
    if (!ack.accepted) {
      return;
    }
    if (ack.subscriptionId !== this.subscriptionId || !this.#sessionMatches(ack.gatewaySessionId)) {
      this.#dropStale('SubscriptionAck');
      return;
    }
    if (this.isTerminal) {
      // Ended locally (cancelled, or faulted before the acknowledgement) while the request was in flight: the gateway
      // holds a registration nobody will use. Release it now, without waiting for an invocation result that may never
      // come; the claim keeps it exactly once. The handle is not reactivated.
      if (!this.#ack) {
        this.#ack = ack;
        this.#preAck.length = 0;
        this.#startRelease();
      }
      return;
    }
    if (this.#ack) {
      if (!sameAcknowledgement(this.#ack, ack)) {
        this.#dropStale('SubscriptionAck');
      }
      return;
    }
    this.#activate(ack);
  }

  handleEvent(kind: EventKind | 'SubscriptionAck', payload: unknown): void {
    if (this.#pendingEnd) return;
    if (this.isTerminal && kind !== 'SubscriptionAck') return;
    this.#guard(() => {
      const identity = eventIdentity(payload, kind);
      if (
        kind === 'SubscriptionAck' &&
        this.replacing &&
        this.#ack &&
        identity.subscriptionRevision === this.#ack.revision + 1 &&
        identity.generation === this.#ack.generation &&
        this.#sessionMatches(identity.gatewaySessionId)
      ) {
        const next = validateSubscriptionAck(payload, this.reports);
        if (!next.accepted) return;
        const previous = this.#streams;
        this.#deferredGap = undefined;
        // A shared batch may be waiting for both consumers. Count it once.
        this.#dropped +=
          new Set([...this.#queue, ...this.#outbox].map((entry) => entry.index)).size + this.#pendingLive.length;
        this.#queue.length = this.#outbox.length = 0;
        this.selection = this.replacing;
        this.replacing = undefined;
        this.#streams = new Set(this.selection.streams.map(selectionKey));
        this.#cache?.own(this, this.selection.streams);
        this.#reset(this.selection.includeSnapshot ?? true, previous);
        this.#ack = undefined;
        this.#activate(next);
        return;
      }
      if (!this.#accepts(identity, kind)) return;
      if (kind === 'SubscriptionAck') {
        this.#handleAckEvent(validateSubscriptionAck(payload, this.reports));
      } else if (!this.#ack) {
        this.#stage({ kind, identity, payload });
      } else {
        this.#applyEvent(kind, payload);
      }
    });
  }

  #applyEvent(kind: EventKind, payload: unknown): void {
    switch (kind) {
      case 'ReportBatch': {
        if (!this.reports) throw new MoavProtocolError(kind, '$', 'unexpected report batch');
        const r = new Reader(kind),
          o = r.object(payload, '$');
        r.envelope(o, '$');
        r.int64(o, 'batchSequence', '$');
        r.list(o, 'observations', '$', (v, p) => r.reportObservation(v, p));
        this.#acceptBatch(payload as ReportBatch);
        break;
      }
      case 'SignalBatch':
        if (this.reports) throw new MoavProtocolError(kind, '$', 'unexpected signal batch');
        this.#acceptBatch(validateSignalBatch(payload));
        break;
      case 'Snapshot':
        if (this.reports) {
          const r = new Reader(kind),
            o = r.object(payload, '$');
          r.envelope(o, '$');
          r.int64(o, 'boundarySequence', '$');
          r.list(o, 'states', '$', (v, p) => {
            r.reportKey(v, p);
            const state = r.object(v, p);
            if ('latest' in state) r.reportObservation(state['latest'], p);
          });
          this.#applySnapshot(payload as SnapshotComplete & { states: CurrentReportState[] });
        } else this.#applySnapshot(validateSnapshotChunk(payload));
        break;
      case 'SnapshotComplete':
        this.#applySnapshotComplete(validateSnapshotComplete(payload));
        break;
      case 'DeliveryGap':
        this.#applyGap(validateDeliveryGap(payload));
        break;
    }
  }

  /**
   * Marks the subscription accepted from the `SubscriptionAck` event.
   * Events staged before the acknowledgement are replayed in arrival order if they carry its generation and revision;
   * the rest are dropped and counted as stale and never count against the buffer. Matching batches enter the delivery
   * buffer only now, so the overflow policy applies to them alone. A replayed closing gap ends the handle.
   */
  #activate(ack: SubscriptionAck): void {
    if (this.isTerminal || this.#ack) {
      return;
    }
    this.#ack = ack;
    this.#state = this.#backfill
      ? 'recovering'
      : this.#includeSnapshot && !this.#snapshotDone
        ? 'initializing'
        : 'live';
    for (const event of this.#preAck.splice(0)) {
      if (this.isTerminal || this.#pendingEnd) {
        break;
      }
      if (!this.#matchesAck(event.identity, ack)) {
        this.#dropStale(event.kind);
        continue;
      }
      this.#guard(() => this.#applyEvent(event.kind, event.payload));
    }
  }

  #stage(event: PreAckEvent): void {
    if (this.#preAck.length >= this.bufferCapacity + STAGING_SLACK) {
      this.fault(
        new MoavSubscriptionError(
          'BUFFER_OVERFLOW',
          `Subscription '${this.subscriptionId}' received more than ${this.bufferCapacity + STAGING_SLACK} events ` +
            'before its acknowledgement.',
          this.subscriptionId,
        ),
      );
      return;
    }
    this.#preAck.push(event);
  }

  /**
   * A snapshot is captured at one ingestion boundary: the first chunk fixes it, and every later chunk and the
   * completion must carry the same `boundarySequence`. A mismatch faults (and releases) the subscription.
   */
  #sameBoundary(boundary: string, context: string): boolean {
    if (this.#snapshotBoundary === undefined) {
      this.#snapshotBoundary = boundary;
      return true;
    }
    if (boundary === this.#snapshotBoundary) {
      return true;
    }
    this.fault(
      new MoavProtocolError(
        context,
        '$.boundarySequence',
        `must be the snapshot boundary '${this.#snapshotBoundary}' of the first chunk`,
      ),
    );
    return false;
  }

  /** An acknowledged-identity batch: nested identities and values checked, then delivered. */
  #acceptBatch(batch: LiveBatch): void {
    batch.observations.forEach((observation, i) => {
      this.#checkObservation(observation, 'SignalBatch', `$.observations[${i}]`);
    });
    if (this.#snapshotDone) this.#checkLiveBoundary(batch);
    if (!this.#snapshotDone || this.#flushingSnapshot) {
      this.#enqueue(this.#pendingLive, batch);
      return;
    }
    this.#deliverLive(batch);
  }

  #checkLiveBoundary(batch: LiveBatch): void {
    if (this.#snapshotBoundary !== undefined) {
      const boundary = BigInt(this.#snapshotBoundary);
      const i = batch.observations.findIndex((o) => BigInt(o.ingestionSequence) <= boundary);
      if (i >= 0) {
        throw new MoavProtocolError(
          'SignalBatch',
          `$.observations[${i}].ingestionSequence`,
          'must exceed the snapshot boundary',
        );
      }
    }
  }

  #deliverLive(batch: LiveBatch): void {
    const gaps = this.#discontinuities;
    this.#trackSequence(batch.batchSequence);
    if (this.#backfill) {
      if (gaps !== this.#discontinuities) {
        this.fault(
          new MoavSubscriptionError(
            'INCOMPLETE_RECOVERY',
            'Live batch discontinuity during backfill',
            this.subscriptionId,
          ),
        );
        return;
      }
      if (this.#overlap.length >= this.bufferCapacity) {
        this.fault(
          new MoavSubscriptionError('BUFFER_OVERFLOW', 'Live overlap exceeded recovery buffer', this.subscriptionId),
        );
        return;
      }
      this.#overlap.push(batch);
      return;
    }
    if (typeof this.selection.recovery === 'object') {
      const unique = this.#unique(batch);
      if (unique.observations.length) this.#deliver(unique);
    } else this.#deliver(batch);
  }

  #applySnapshot(chunk: SnapshotChunk | (SnapshotComplete & { states: CurrentReportState[] })): void {
    if (this.#snapshotDone) {
      return;
    }
    if (!this.#sameBoundary(chunk.boundarySequence, 'Snapshot')) {
      return;
    }
    chunk.states.forEach((state, i) => {
      const path = `$.states[${i}]`;
      const key = selectionKey(state);
      if (!this.#expectedSnapshot.has(key)) {
        throw new MoavProtocolError('Snapshot', path, 'must be one of the requested streams');
      }
      if (this.#snapshotStates.has(key)) throw new MoavProtocolError('Snapshot', path, 'duplicate stream state');
      this.#snapshotStates.set(key, state);
      if (state.latest) {
        this.#checkObservation(state.latest, 'Snapshot', `${path}.latest`, key);
      }
      if ('lastValid' in state && state.lastValid) {
        this.#checkObservation(state.lastValid, 'Snapshot', `${path}.lastValid`, key);
      }
    });
  }

  /**
   * Nested identity and value representation of one delivered observation: it must carry the acknowledged gateway
   * session and belong to a requested stream (or to `stateKey` inside a snapshot state). Throws MoavProtocolError.
   */
  #checkObservation(
    observation: SignalObservation | ReportObservation,
    context: string,
    path: string,
    stateKey?: string,
  ): void {
    if (observation.gatewaySessionId !== this.#ack?.gatewaySessionId) {
      throw new MoavProtocolError(context, `${path}.gatewaySessionId`, 'must be the acknowledged gateway session');
    }
    const key = selectionKey(observation);
    if (stateKey === undefined ? !this.#streams.has(key) : key !== stateKey) {
      throw new MoavProtocolError(
        context,
        path,
        stateKey === undefined ? 'must belong to one of the requested streams' : "must belong to its state's stream",
      );
    }
    if (
      stateKey !== undefined &&
      this.#snapshotBoundary !== undefined &&
      BigInt(observation.ingestionSequence) > BigInt(this.#snapshotBoundary)
    ) {
      throw new MoavProtocolError(context, `${path}.ingestionSequence`, 'must not exceed the snapshot boundary');
    }
    if ('signalId' in observation && !this.#inspect(observation, context, path)) {
      this.#unverified++;
    }
    this.guard?.accept(observation);
  }

  /** Runs a check; a protocol violation inside an acknowledged envelope faults the handle (and releases it). */
  #guard(check: () => void): void {
    try {
      check();
    } catch (error) {
      const violation = error instanceof Error ? error : new Error(String(error));
      this.#logger?.error?.(`moav: ${subscriptionContext(this)} ${violation.message}`);
      this.fault(violation);
    }
  }

  #applySnapshotComplete(complete: SnapshotComplete): void {
    if (this.#snapshotDone) {
      return;
    }
    if (!this.#sameBoundary(complete.boundarySequence, 'SnapshotComplete')) {
      return;
    }
    if (this.#snapshotStates.size !== this.#expectedSnapshot.size)
      throw new MoavProtocolError('SnapshotComplete', '$', 'missing stream state');
    this.#snapshotDone = true;
    // A complete snapshot ends the outage, including one that replaced a failed backfill. During a backfill it does
    // not: the scan still needs the outage start and its own checkpoint.
    if (!this.#backfill) {
      this.interruptedAt = 0;
      if (this.snapshotCheckpoint) {
        this.checkpoint = this.snapshotCheckpoint;
        this.snapshotCheckpoint = undefined;
      }
    }
    for (const state of this.#snapshotStates.values()) {
      if (state.latest) this.#cache?.write(this, [state.latest], false);
      else this.#cache?.forget(this, state, this.ack.gatewaySessionId, BigInt(complete.boundarySequence));
    }
    this.#resolveSnapshot([...this.#snapshotStates.values()]);
    this.#snapshotStates.clear();
    for (const batch of this.#pendingLive) this.#checkLiveBoundary(batch);
    if (this.#state === 'initializing') {
      this.#state = 'live';
      // Let snapshot promise continuations run before callbacks, preserving arrival order during the handoff.
      this.#flushingSnapshot = true;
      const snapshot = this.snapshot;
      queueMicrotask(() => {
        if (snapshot !== this.snapshot) return;
        for (let batch = this.#pendingLive.shift(); batch; batch = this.#pendingLive.shift()) {
          this.#guard(() => this.#deliverLive(batch));
        }
        this.#flushingSnapshot = false;
        this.#finishPendingEnd();
      });
    } else if (this.#backfill) {
      // Live batches that raced the snapshot join the overlap buffer.
      for (let batch = this.#pendingLive.shift(); batch; batch = this.#pendingLive.shift()) this.#deliverLive(batch);
    }
  }

  #applyGap(gap: DeliveryGap): void {
    this.#gaps.push(gap);
    if (this.#backfill) this.recoveryError = new MoavDeliveryGapError(gap);
    if (this.replacing) {
      this.#deferredGap = gap;
      return;
    }
    this.#closeForGap(gap);
  }

  rejectReplacement() {
    this.replacing = undefined;
    const gap = this.#deferredGap;
    this.#deferredGap = undefined;
    if (gap) this.#closeForGap(gap);
  }

  #closeForGap(gap: DeliveryGap) {
    this.#logger?.warn?.(`moav: ${subscriptionContext(this)} delivery gap: ${gap.lost} lost (${gap.reason})`);
    // The gateway closed the subscription itself: nothing to release.
    this.claimRelease();
    this.#closedByGateway = true;
    this.terminate('faulted', new MoavDeliveryGapError(gap));
  }

  #sessionMatches(gatewaySessionId: string): boolean {
    return this.#expectedSession === undefined || gatewaySessionId === this.#expectedSession;
  }

  #matchesAck(envelope: Envelope, ack: SubscriptionAck): boolean {
    return (
      envelope.gatewaySessionId === ack.gatewaySessionId &&
      envelope.generation === ack.generation &&
      envelope.subscriptionRevision === ack.revision
    );
  }

  /** Identity check of a routed envelope: the acknowledged identity once known, else the connection's session. */
  #accepts(envelope: Envelope, kind: string): boolean {
    const ok = this.#ack ? this.#matchesAck(envelope, this.#ack) : this.#sessionMatches(envelope.gatewaySessionId);
    if (!ok) {
      this.#dropStale(kind);
    }
    return ok;
  }

  #dropStale(kind: string): void {
    this.#stale++;
    this.#logger?.debug?.(`moav: ${subscriptionContext(this)} dropped a stale ${kind}`);
  }

  /** Ends the handle locally: wakes iterators, rejects a pending snapshot and resolves `closed`. */
  terminate(state: 'closed' | 'interrupted' | 'faulted', error?: Error): void {
    if (this.isTerminal) {
      return;
    }
    // Keep the snapshot handoff ordered even when a terminal event shares the receive turn.
    if (state !== 'closed' && (this.#flushingSnapshot || this.#draining || this.#drainScheduled)) {
      this.#pendingEnd ??= () => this.terminate(state, error);
      return;
    }
    this.#ended = true;
    this.#cache?.release(this);
    this.controller.abort();
    this.#overlap = [];
    this.#seen.clear();
    this.#state = state;
    this.#closeError = error;
    this.#callbacks.clear();
    this.#outbox.length = 0;
    this.#pendingLive.length = 0;
    this.#preAck.length = 0;
    const errorCallbacks = [...this.#errorCallbacks];
    this.#errorCallbacks.clear();
    if (!this.#snapshotDone) {
      this.#snapshotDone = true;
      this.#snapshotStates.clear();
      this.#rejectSnapshot(error ?? new Error('The subscription ended before its snapshot completed.'));
    }
    if (state === 'closed' || !this.#ack) {
      // Explicit disposal and rejected registrations retain no queued deliveries.
      this.#queue.length = 0;
    }
    const waiter = this.#waiter;
    this.#waiter = undefined;
    if (waiter) {
      if (error && state !== 'closed') {
        waiter.owner.errorReported = true;
        waiter.reject(error);
      } else {
        waiter.resolve(DONE);
      }
    }
    this.#resolveClosed(error ? { state, error } : { state });
    if (error && state !== 'closed') {
      for (const callback of errorCallbacks) {
        this.#invoke('onError', () => callback(error));
      }
    }
  }

  // ---- Public API ---------------------------------------------------------------------------------------------------

  onBatch(callback: LiveCallback): () => void {
    if (this.isTerminal) {
      return () => undefined;
    }
    const first = this.#callbacks.size === 0;
    this.#callbacks.add(callback);
    if (first && !this.#iterator && this.#queue.length > 0) {
      // Hand the backlog to callbacks asynchronously (the caller never re-enters its own registration). Later batches
      // queue behind it in the outbox, so delivery order is preserved. Only batches newer than the last one callbacks
      // received are handed over: a batch left behind by an iterator that callbacks already saw is never replayed,
      // and an older one is never delivered after a newer one.
      const fresh = this.#queue.splice(0).filter((entry) => entry.index > this.#callbackCursor);
      if (fresh.length > 0) {
        this.#outbox.push(...fresh.map((entry) => ({ ...entry, shared: false })));
        this.#scheduleDrain();
      }
    }
    return () => {
      this.#callbacks.delete(callback);
      if (!this.#callbacks.size) {
        // An iterator may have started while callback delivery was scheduled.
        const backlog: Entry[] = this.#outbox.splice(0).filter((entry) => !entry.shared);
        if (!backlog.length) return;
        const pending = backlog.concat(this.#queue.splice(0)).sort((a, b) => a.index - b.index);
        for (const entry of pending) {
          this.#offerToIterator(entry);
          if (this.isTerminal) break;
        }
      }
    };
  }

  onError(callback: ErrorCallback): () => void {
    if (this.isTerminal) {
      return () => undefined;
    }
    this.#errorCallbacks.add(callback);
    return () => {
      this.#errorCallbacks.delete(callback);
    };
  }

  unsubscribe(options?: { signal?: AbortSignal | undefined }): Promise<void> {
    this.#cache?.releaseDetached(this);
    this.#releasing ??= this.#releaseOnce();
    return raceAbort(this.#releasing, options?.signal);
  }

  dispose(): Promise<void> {
    return this.unsubscribe();
  }

  [Symbol.asyncIterator](): AsyncIterator<LiveBatch> {
    if (this.#iterator) {
      throw new Error('A SignalSubscription supports one active async iterator at a time.');
    }
    const state: IteratorState = { done: false, errorReported: false };
    this.#iterator = state;
    // Reserve older, undelivered entries before any new arrival can satisfy next().
    for (const entry of this.#outbox) {
      if (!entry.shared) {
        entry.shared = true;
        this.#offerToIterator(entry);
      }
    }
    return {
      next: () => {
        if (state.done) {
          return Promise.resolve(DONE);
        }
        return this.#next(state).then(
          (result) => {
            if (result.done) {
              this.#finishIterator(state);
            }
            return result;
          },
          (error: unknown) => {
            this.#finishIterator(state);
            throw error;
          },
        );
      },
      return: () => {
        this.#finishIterator(state);
        return Promise.resolve(DONE);
      },
    };
  }

  /** Ends one iterator. Idempotent; only the active iterator's own pending read is settled. */
  #finishIterator(state: IteratorState): void {
    if (state.done) {
      return;
    }
    state.done = true;
    if (this.#iterator !== state) {
      return;
    }
    this.#iterator = undefined;
    const waiter = this.#waiter;
    if (waiter?.owner === state) {
      this.#waiter = undefined;
      waiter.resolve(DONE);
    }
  }

  // ---- Internals ----------------------------------------------------------------------------------------------------

  async #releaseOnce(): Promise<void> {
    const notifyGateway = this.#ack !== undefined && this.claimRelease();
    this.terminate('closed');
    if (notifyGateway) {
      await this.#release(this);
    }
  }

  #next(state: IteratorState): Promise<IteratorResult<LiveBatch>> {
    const entry = this.#queue.shift();
    if (entry) {
      return Promise.resolve({ done: false, value: entry.batch });
    }
    if (this.isTerminal) {
      // Each iterator learns about an abnormal end once (faulted/interrupted throw; closed completes).
      if (this.#closeError && this.#state !== 'closed' && !state.errorReported) {
        state.errorReported = true;
        return Promise.reject(this.#closeError);
      }
      return Promise.resolve(DONE);
    }
    if (this.#waiter) {
      return Promise.reject(new Error('next() called again before the previous call settled.'));
    }
    return new Promise<IteratorResult<LiveBatch>>((resolve, reject) => {
      this.#waiter = { owner: state, resolve, reject };
    });
  }

  #offerToIterator(entry: Entry): void {
    const waiter = this.#waiter;
    if (waiter) {
      this.#waiter = undefined;
      waiter.resolve({ done: false, value: entry.batch });
    } else {
      this.#enqueue(this.#queue, entry);
    }
  }

  #deliver(batch: LiveBatch): void {
    // Decide buffering before any callback runs: a callback that removes itself must not cause a replay.
    this.#cache?.write(this, batch.observations, batch.recovered === true);
    const index = this.#nextIndex++;
    const toIterator = this.#iterator !== undefined || this.#callbacks.size === 0;
    const toCallbacks = this.#callbacks.size > 0;
    if (toIterator) {
      this.#offerToIterator({ index, batch });
    }
    if (toCallbacks && !this.isTerminal) {
      this.#outbox.push({ index, batch, shared: toIterator });
      if (!this.#drainScheduled) {
        this.#drain();
      }
    }
  }

  #scheduleDrain(): void {
    if (this.#drainScheduled) {
      return;
    }
    this.#drainScheduled = true;
    queueMicrotask(() => {
      this.#drainScheduled = false;
      this.#drain();
    });
  }

  /** Delivers outbox batches in order. Re-entrant calls (a callback causing delivery) only append. */
  #drain(): void {
    if (this.#draining) {
      return;
    }
    this.#draining = true;
    try {
      for (let entry = this.#outbox.shift(); entry; entry = this.#outbox.shift()) {
        for (const callback of [...this.#callbacks]) {
          if (this.#callbacks.has(callback)) {
            this.#callbackCursor = entry.index;
            this.#invoke('onBatch', () => callback(entry.batch));
          }
        }
      }
    } finally {
      this.#draining = false;
      this.#finishPendingEnd();
    }
  }

  #finishPendingEnd(): void {
    if (this.#flushingSnapshot || this.#draining || this.#drainScheduled) return;
    const end = this.#pendingEnd;
    this.#pendingEnd = undefined;
    end?.();
  }

  #enqueue<T>(queue: T[], entry: T): void {
    if (queue.length >= this.bufferCapacity) {
      if (this.overflowPolicy === 'fault') {
        this.fault(
          new MoavSubscriptionError(
            'BUFFER_OVERFLOW',
            `Subscription '${this.subscriptionId}' buffered more than ${this.bufferCapacity} batches.`,
            this.subscriptionId,
          ),
        );
        return;
      }
      queue.shift();
      this.#dropped++;
    }
    queue.push(entry);
  }

  #invoke(name: string, call: () => void): void {
    const report = (reason: unknown) => {
      const detail = reason instanceof Error ? reason.message : typeof reason === 'string' ? reason : 'unknown reason';
      this.#logger?.error?.(`moav: ${subscriptionContext(this)} ${name} callback failed: ${detail}`);
    };
    try {
      const result: unknown = call();
      if (result !== undefined) void Promise.resolve(result).catch(report);
    } catch (error) {
      report(error);
    }
  }

  #trackSequence(text: string): void {
    let sequence: bigint;
    try {
      sequence = BigInt(text);
    } catch {
      return;
    }
    if (sequence !== this.#lastSequence + 1n) {
      this.#discontinuities++;
    }
    this.#lastSequence = sequence;
  }
}
