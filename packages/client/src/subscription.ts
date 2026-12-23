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
  streamIdentity,
  eventIdentity,
  validateSignalBatch,
  validateSnapshotChunk,
  validateSnapshotComplete,
  validateDeliveryGap,
  validateSubscriptionAck,
} from './validate.js';

type Envelope = ReturnType<typeof eventIdentity>;
type EventKind = 'SignalBatch' | 'Snapshot' | 'SnapshotComplete' | 'DeliveryGap';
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

/**
 * Handle states (sdk.md). M1 uses `pending` → (`initializing`) → `live` → one terminal state:
 * `closed` (unsubscribed, disposed or client disconnected), `interrupted` (the real-time connection dropped; M1 does
 * not recover subscriptions, so this is terminal) or `faulted` (the gateway reported a closing `DeliveryGap`, or the
 * client buffer overflowed under the `fault` policy).
 * `recovering` is reserved for later milestones.
 */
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
export interface SignalSubscription extends AsyncIterable<SignalBatch> {
  readonly subscriptionId: string;
  /** The accepted acknowledgement. */
  readonly ack: SubscriptionAck;
  readonly state: SubscriptionState;
  /**
   * Current state captured at the snapshot boundary, resolved at `SnapshotComplete`. Resolves to `[]` when the
   * subscription was created with `includeSnapshot: false`. Rejects if the handle ends before the snapshot completes.
   */
  readonly snapshot: Promise<readonly CurrentSignalState[]>;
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
  onBatch(callback: BatchCallback): () => void;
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

interface Waiter {
  readonly owner: IteratorState;
  resolve(result: IteratorResult<SignalBatch>): void;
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
  readonly batch: SignalBatch;
}

const DONE: IteratorResult<SignalBatch> = { done: true, value: undefined };

/** Internal implementation of {@link SignalSubscription}, driven by the client's event router. */
export class SubscriptionHandle implements SignalSubscription {
  readonly wireId: string;
  readonly subscriptionId: string;
  readonly bufferCapacity: number;
  readonly overflowPolicy: OverflowPolicy;
  readonly snapshot: Promise<readonly CurrentSignalState[]>;
  readonly closed: Promise<SubscriptionCloseInfo>;

  #ack: SubscriptionAck | undefined;
  #state: SubscriptionState = 'pending';
  #closeError: Error | undefined;
  readonly #includeSnapshot: boolean;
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
  readonly #callbacks = new Set<BatchCallback>();
  readonly #errorCallbacks = new Set<ErrorCallback>();
  readonly #gaps: DeliveryGap[] = [];
  readonly #snapshotStates = new Map<string, CurrentSignalState>();
  #snapshotDone = false;
  readonly #pendingLive: SignalBatch[] = [];
  #flushingSnapshot = false;
  #pendingEnd: (() => void) | undefined;
  #resolveSnapshot!: (states: readonly CurrentSignalState[]) => void;
  #rejectSnapshot!: (error: unknown) => void;
  #resolveClosed!: (info: SubscriptionCloseInfo) => void;
  #waiter: Waiter | undefined;
  #dropped = 0;
  #discontinuities = 0;
  #lastSequence: bigint | undefined;
  #releasing: Promise<void> | undefined;
  /** Set once someone owns releasing the gateway registration (or the gateway/connection already released it). */
  #releaseClaimed = false;
  /** Batches waiting for serialized callback delivery. */
  readonly #outbox: (Entry & { shared: boolean })[] = [];
  #draining = false;
  #drainScheduled = false;
  readonly #expectedSession: string | undefined;
  #stale = 0;
  /**
   * Batches, Snapshot, SnapshotComplete and DeliveryGap events staged until the acknowledgement reveals
   * generation/revision. Separate from the delivery buffer: the overflow policy applies only to matching batches, on
   * activation.
   */
  readonly #preAck: PreAckEvent[] = [];
  /** Identities of the requested streams; nested observations must belong to one of them. */
  readonly #streams: ReadonlySet<string>;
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
    streams: readonly { providerId: string; entityId?: string | null; signalId: string }[];
    /** Value-representation check; defaults to structural validation only. */
    inspect?: ObservationInspector | undefined;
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
    this.#streams = new Set(options.streams.map(streamIdentity));
    this.#inspect = options.inspect ?? (() => false);
    this.snapshot = new Promise<readonly CurrentSignalState[]>((resolve, reject) => {
      this.#resolveSnapshot = resolve;
      this.#rejectSnapshot = reject;
    });
    // Observed here so an unconsumed snapshot rejection never becomes an unhandled rejection.
    this.snapshot.catch(() => undefined);
    if (!options.includeSnapshot) {
      this.#snapshotDone = true;
      this.#resolveSnapshot([]);
    }
    this.closed = new Promise<SubscriptionCloseInfo>((resolve) => {
      this.#resolveClosed = resolve;
    });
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
    return this.#state === 'closed' || this.#state === 'interrupted' || this.#state === 'faulted';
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
      if (!this.#accepts(identity, kind)) return;
      if (kind === 'SubscriptionAck') {
        this.#handleAckEvent(validateSubscriptionAck(payload));
      } else if (!this.#ack) {
        this.#stage({ kind, identity, payload });
      } else {
        this.#applyEvent(kind, payload);
      }
    });
  }

  #applyEvent(kind: EventKind, payload: unknown): void {
    switch (kind) {
      case 'SignalBatch':
        this.#acceptBatch(validateSignalBatch(payload));
        break;
      case 'Snapshot':
        this.#applySnapshot(validateSnapshotChunk(payload));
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
    this.#state = this.#includeSnapshot && !this.#snapshotDone ? 'initializing' : 'live';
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
  #acceptBatch(batch: SignalBatch): void {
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

  #checkLiveBoundary(batch: SignalBatch): void {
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

  #deliverLive(batch: SignalBatch): void {
    this.#trackSequence(batch.batchSequence);
    this.#deliver(batch);
  }

  #applySnapshot(chunk: SnapshotChunk): void {
    if (this.#snapshotDone) {
      return;
    }
    if (!this.#sameBoundary(chunk.boundarySequence, 'Snapshot')) {
      return;
    }
    chunk.states.forEach((state, i) => {
      const path = `$.states[${i}]`;
      const key = streamIdentity(state);
      if (!this.#streams.has(key)) {
        throw new MoavProtocolError('Snapshot', path, 'must be one of the requested streams');
      }
      if (this.#snapshotStates.has(key)) throw new MoavProtocolError('Snapshot', path, 'duplicate stream state');
      this.#snapshotStates.set(key, state);
      if (state.latest) {
        this.#checkObservation(state.latest, 'Snapshot', `${path}.latest`, key);
      }
      if (state.lastValid) {
        this.#checkObservation(state.lastValid, 'Snapshot', `${path}.lastValid`, key);
      }
    });
  }

  /**
   * Nested identity and value representation of one delivered observation: it must carry the acknowledged gateway
   * session and belong to a requested stream (or to `stateKey` inside a snapshot state). Throws MoavProtocolError.
   */
  #checkObservation(observation: SignalObservation, context: string, path: string, stateKey?: string): void {
    if (observation.gatewaySessionId !== this.#ack?.gatewaySessionId) {
      throw new MoavProtocolError(context, `${path}.gatewaySessionId`, 'must be the acknowledged gateway session');
    }
    const key = streamIdentity(observation);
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
    if (!this.#inspect(observation, context, path)) {
      this.#unverified++;
    }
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
    this.#snapshotDone = true;
    this.#resolveSnapshot([...this.#snapshotStates.values()]);
    this.#snapshotStates.clear();
    for (const batch of this.#pendingLive) this.#checkLiveBoundary(batch);
    if (this.#state === 'initializing') {
      this.#state = 'live';
      // Let snapshot promise continuations run before callbacks, preserving arrival order during the handoff.
      this.#flushingSnapshot = true;
      queueMicrotask(() => {
        for (let batch = this.#pendingLive.shift(); batch; batch = this.#pendingLive.shift()) {
          this.#deliverLive(batch);
        }
        this.#flushingSnapshot = false;
        this.#finishPendingEnd();
      });
    }
  }

  #applyGap(gap: DeliveryGap): void {
    this.#gaps.push(gap);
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
    if (!this.#ack) {
      // Never acknowledged (rejected or aborted): buffered events are discarded.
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

  onBatch(callback: BatchCallback): () => void {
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
    this.#releasing ??= this.#releaseOnce();
    return raceAbort(this.#releasing, options?.signal);
  }

  dispose(): Promise<void> {
    return this.unsubscribe();
  }

  [Symbol.asyncIterator](): AsyncIterator<SignalBatch> {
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

  #next(state: IteratorState): Promise<IteratorResult<SignalBatch>> {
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
    return new Promise<IteratorResult<SignalBatch>>((resolve, reject) => {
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

  #deliver(batch: SignalBatch): void {
    // Decide buffering before any callback runs: a callback that removes itself must not cause a replay.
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
    if (this.#lastSequence !== undefined && sequence !== this.#lastSequence + 1n) {
      this.#discontinuities++;
    }
    this.#lastSequence = sequence;
  }
}
