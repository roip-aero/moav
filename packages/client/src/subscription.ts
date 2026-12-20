import { raceAbort } from './abort.js';
import { MoavDeliveryGapError, MoavSubscriptionError } from './errors.js';
import type { MoavLogger } from './logger.js';
import type { CurrentSignalState, DeliveryGap, SignalBatch, SnapshotChunk, SubscriptionAck } from './types.js';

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
  /** Registers a callback for every subsequent batch. Returns a function that removes it. */
  onBatch(callback: BatchCallback): () => void;
  /**
   * Registers a callback invoked once when the handle ends abnormally: `MoavDeliveryGapError` (code `DELIVERY_GAP`,
   * resubscribe), `MoavSubscriptionError` `BUFFER_OVERFLOW`, or `MoavConnectionError` (connection interrupted). Not
   * called for `unsubscribe()`, `dispose()` or `disconnect()`. Returns a function that removes it.
   */
  onError(callback: ErrorCallback): () => void;
  /** Releases the gateway subscription. Idempotent; concurrent calls share one release. */
  unsubscribe(options?: { signal?: AbortSignal | undefined }): Promise<void>;
  /** Same as `unsubscribe()`. */
  dispose(): Promise<void>;
}

/** Releases the gateway-side registration of a handle; supplied by the owning client. */
export type ReleaseSubscription = (handle: SubscriptionHandle) => Promise<void>;

interface Waiter {
  resolve(result: IteratorResult<SignalBatch>): void;
  reject(error: unknown): void;
}

/** Internal implementation of {@link SignalSubscription}, driven by the client's event router. */
export class SubscriptionHandle implements SignalSubscription {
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
  readonly #queue: SignalBatch[] = [];
  readonly #callbacks = new Set<BatchCallback>();
  readonly #errorCallbacks = new Set<ErrorCallback>();
  readonly #gaps: DeliveryGap[] = [];
  readonly #snapshotStates: CurrentSignalState[] = [];
  #snapshotDone = false;
  #resolveSnapshot!: (states: readonly CurrentSignalState[]) => void;
  #rejectSnapshot!: (error: unknown) => void;
  #resolveClosed!: (info: SubscriptionCloseInfo) => void;
  #waiter: Waiter | undefined;
  #iterating = false;
  #errorReported = false;
  #dropped = 0;
  #discontinuities = 0;
  #lastSequence: bigint | undefined;
  #releasing: Promise<void> | undefined;

  constructor(options: {
    subscriptionId: string;
    includeSnapshot: boolean;
    bufferCapacity: number;
    overflowPolicy: OverflowPolicy;
    release: ReleaseSubscription;
    logger: MoavLogger | undefined;
  }) {
    if (!Number.isInteger(options.bufferCapacity) || options.bufferCapacity < 1) {
      throw new RangeError('bufferCapacity must be a positive integer.');
    }
    this.subscriptionId = options.subscriptionId;
    this.bufferCapacity = options.bufferCapacity;
    this.overflowPolicy = options.overflowPolicy;
    this.#includeSnapshot = options.includeSnapshot;
    this.#release = options.release;
    this.#logger = options.logger;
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

  /** True once accepted (by the `SubscriptionAck` event or the invocation result). */
  get isAcknowledged(): boolean {
    return this.#ack !== undefined;
  }

  /** True once the handle reached `closed`, `interrupted` or `faulted`. */
  get isTerminal(): boolean {
    return this.#state === 'closed' || this.#state === 'interrupted' || this.#state === 'faulted';
  }

  /** The error that ended the handle, if any. */
  get closeError(): Error | undefined {
    return this.#closeError;
  }

  // ---- Router input -------------------------------------------------------------------------------------------------

  handleSnapshot(chunk: SnapshotChunk): void {
    if (this.isTerminal || this.#snapshotDone) {
      return;
    }
    if (this.#state === 'pending') {
      this.#state = 'initializing';
    }
    this.#snapshotStates.push(...chunk.states);
  }

  handleSnapshotComplete(): void {
    if (this.isTerminal || this.#snapshotDone) {
      return;
    }
    this.#snapshotDone = true;
    this.#resolveSnapshot([...this.#snapshotStates]);
    this.#snapshotStates.length = 0;
    if (this.#ack && this.#state === 'initializing') {
      this.#state = 'live';
    }
  }

  handleBatch(batch: SignalBatch): void {
    if (this.isTerminal) {
      return;
    }
    if (this.#ack && batch.subscriptionRevision < this.#ack.revision) {
      this.#logger?.debug?.(`moav: discarding batch of obsolete revision ${batch.subscriptionRevision}`);
      return;
    }
    this.#trackSequence(batch.batchSequence);
    if (!this.#ack) {
      // Live batches may overtake the acknowledgement: hold them until the subscription is accepted.
      this.#enqueue(batch);
      return;
    }
    this.#deliver(batch);
  }

  /**
   * The gateway reported lost observations. A closing gap ends the handle as `faulted` with `MoavDeliveryGapError`; the
   * gateway already released the subscription, so nothing is sent back.
   */
  handleDeliveryGap(gap: DeliveryGap): void {
    if (this.isTerminal) {
      return;
    }
    this.#gaps.push(gap);
    this.#logger?.warn?.(`moav: delivery gap on '${this.subscriptionId}': ${gap.lost} lost (${gap.reason})`);
    if (gap.closed) {
      this.terminate('faulted', new MoavDeliveryGapError(gap));
    }
  }

  /**
   * Marks the subscription accepted (from the `SubscriptionAck` event or the invocation result, whichever is first).
   * Buffered batches stay queued for the first consumer.
   */
  activate(ack: SubscriptionAck): void {
    if (this.isTerminal || this.#ack) {
      return;
    }
    this.#ack = ack;
    this.#state = this.#includeSnapshot && !this.#snapshotDone ? 'initializing' : 'live';
  }

  /** Ends the handle locally: wakes iterators, rejects a pending snapshot and resolves `closed`. */
  terminate(state: 'closed' | 'interrupted' | 'faulted', error?: Error): void {
    if (this.isTerminal) {
      return;
    }
    this.#state = state;
    this.#closeError = error;
    this.#callbacks.clear();
    const errorCallbacks = [...this.#errorCallbacks];
    this.#errorCallbacks.clear();
    if (!this.#snapshotDone) {
      this.#snapshotDone = true;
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
        this.#errorReported = true;
        waiter.reject(error);
      } else {
        waiter.resolve({ done: true, value: undefined });
      }
    }
    this.#resolveClosed(error ? { state, error } : { state });
    if (error && state !== 'closed') {
      for (const callback of errorCallbacks) {
        try {
          callback(error);
        } catch (callbackError) {
          this.#logger?.error?.(`moav: onError callback threw: ${String(callbackError)}`);
        }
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
    if (first && !this.#iterating && this.#queue.length > 0) {
      // Hand the backlog to the first callback asynchronously, so the caller never re-enters its own registration.
      const backlog = this.#queue.splice(0);
      queueMicrotask(() => {
        for (const batch of backlog) {
          if (this.#callbacks.has(callback)) {
            this.#invoke(callback, batch);
          }
        }
      });
    }
    return () => {
      this.#callbacks.delete(callback);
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
    if (this.#iterating) {
      throw new Error('A SignalSubscription supports one active async iterator at a time.');
    }
    this.#iterating = true;
    return {
      next: () => this.#next(),
      return: () => {
        this.#iterating = false;
        const waiter = this.#waiter;
        this.#waiter = undefined;
        waiter?.resolve({ done: true, value: undefined });
        return Promise.resolve({ done: true, value: undefined });
      },
    };
  }

  // ---- Internals ----------------------------------------------------------------------------------------------------

  async #releaseOnce(): Promise<void> {
    // Terminal handles were already released (connection lost, closing gap, or fault-policy overflow).
    const notifyGateway = this.#ack !== undefined && !this.isTerminal;
    this.terminate('closed');
    if (notifyGateway) {
      await this.#release(this);
    }
  }

  #next(): Promise<IteratorResult<SignalBatch>> {
    const batch = this.#queue.shift();
    if (batch) {
      return Promise.resolve({ done: false, value: batch });
    }
    if (this.isTerminal) {
      this.#iterating = false;
      if (this.#closeError && this.#state !== 'closed' && !this.#errorReported) {
        this.#errorReported = true;
        return Promise.reject(this.#closeError);
      }
      return Promise.resolve({ done: true, value: undefined });
    }
    if (this.#waiter) {
      return Promise.reject(new Error('next() called again before the previous call settled.'));
    }
    return new Promise<IteratorResult<SignalBatch>>((resolve, reject) => {
      this.#waiter = { resolve, reject };
    });
  }

  #deliver(batch: SignalBatch): void {
    for (const callback of [...this.#callbacks]) {
      this.#invoke(callback, batch);
    }
    if (this.#iterating || this.#callbacks.size === 0) {
      const waiter = this.#waiter;
      if (waiter && this.#queue.length === 0) {
        this.#waiter = undefined;
        waiter.resolve({ done: false, value: batch });
      } else {
        this.#enqueue(batch);
      }
    }
  }

  #enqueue(batch: SignalBatch): void {
    if (this.#queue.length >= this.bufferCapacity) {
      if (this.overflowPolicy === 'fault') {
        const error = new MoavSubscriptionError(
          'BUFFER_OVERFLOW',
          `Subscription '${this.subscriptionId}' buffered more than ${this.bufferCapacity} batches.`,
          this.subscriptionId,
        );
        const acknowledged = this.#ack !== undefined;
        this.terminate('faulted', error);
        if (acknowledged) {
          this.#releasing ??= this.#release(this).catch(() => undefined);
        }
        return;
      }
      this.#queue.shift();
      this.#dropped++;
    }
    this.#queue.push(batch);
  }

  #invoke(callback: BatchCallback, batch: SignalBatch): void {
    try {
      callback(batch);
    } catch (error) {
      this.#logger?.error?.(`moav: onBatch callback threw: ${error instanceof Error ? error.message : String(error)}`);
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
