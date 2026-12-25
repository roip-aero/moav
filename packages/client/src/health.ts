import { delay, raceAbort, scheduleTimeout, throwIfAborted } from './abort.js';
import { MoavApiError, MoavConnectionError } from './errors.js';
import { retryDelay, type HubConnectionLike } from './hub.js';
import { isRetryableStatus } from './http.js';
import type { MoavLogger } from './logger.js';
import type { SystemHealth } from './types.js';
import { envelopeSubscriptionId, Reader, validateHealthChanged } from './validate.js';

/** Receives the complete health each time it differs from the last one received. */
export type HealthCallback = (health: SystemHealth) => void | Promise<void>;

export type HealthSubscriptionState = 'pending' | 'live' | 'interrupted' | 'recovering' | 'closed' | 'faulted';

export interface HealthCloseInfo {
  readonly state: 'closed' | 'faulted';
  readonly error?: unknown;
}

/**
 * One health subscription with its own gateway registration. Callback calls never overlap: while one runs, only the
 * newest state waits. A callback that throws or rejects is logged and the handle stays live. After a reconnect the
 * handle is registered again and reconciled through REST, without repeating an unchanged state.
 */
export interface HealthSubscription {
  readonly state: HealthSubscriptionState;
  /** The health last handed to the callback. It may be out of date while the handle is not live. */
  readonly current: SystemHealth | undefined;
  /** Why the handle is `faulted`. */
  readonly error: unknown;
  /** Settles when the handle is `closed` or `faulted`. Never rejects. */
  readonly closed: Promise<HealthCloseInfo>;
  /** Stops delivery and releases the registration. Does not wait for a running callback. Idempotent. */
  unsubscribe(): Promise<void>;
  /** Same as `unsubscribe()`. */
  dispose(): Promise<void>;
}

/** What a handle needs from its client. */
export interface HealthWatchContext {
  readonly hub: HubConnectionLike;
  readonly read: (signal: AbortSignal) => Promise<SystemHealth>;
  readonly timeoutMs: number;
  readonly logger: MoavLogger | undefined;
  readonly remove: () => void;
}

const reader = new Reader('Health subscription');

/** Compares the fields this SDK version knows. */
function sameHealth(a: SystemHealth, b: SystemHealth): boolean {
  return (
    a.status === b.status &&
    a.components.provider === b.components.provider &&
    a.components.history === b.components.history &&
    a.components.requests === b.components.requests &&
    a.sources.length === b.sources.length &&
    a.sources.every((source, i) => {
      const other = b.sources[i];
      return (
        other !== undefined &&
        source.providerId === other.providerId &&
        source.connectivity === other.connectivity &&
        source.activity === other.activity &&
        source.reasonCode === other.reasonCode &&
        source.changedAt === other.changedAt
      );
    })
  );
}

export class HealthWatch implements HealthSubscription {
  state: HealthSubscriptionState = 'pending';
  current: SystemHealth | undefined;
  error: unknown;
  readonly closed: Promise<HealthCloseInfo>;
  #close!: (info: HealthCloseInfo) => void;
  readonly #context: HealthWatchContext;
  readonly #callback: HealthCallback;
  readonly #signal: AbortSignal | undefined;
  /** Aborted when the current registration ends: interrupted, detached or closed. */
  #controller = new AbortController();
  /** Aborted when the connection that owns the registration is gone, so there is nothing to release. */
  readonly #detached = new AbortController();
  #id = '';
  #session = '';
  #generation: string | undefined;
  readonly #early = new Map<string, SystemHealth>();
  #events = 0;
  #registration: Promise<unknown> | undefined;
  #release: Promise<void> | undefined;
  #next: SystemHealth | undefined;
  #delivering = false;

  constructor(context: HealthWatchContext, callback: HealthCallback, signal?: AbortSignal) {
    this.#context = context;
    this.#callback = callback;
    this.#signal = signal;
    this.closed = new Promise((resolve) => (this.#close = resolve));
    context.hub.on('HealthChanged', this.#changed);
    signal?.addEventListener('abort', this.#abort, { once: true });
  }

  /** Registers with the gateway under a fresh wire ID. */
  async start(id: string, session: string): Promise<void> {
    this.#id = id;
    this.#session = session;
    this.#generation = undefined;
    this.#early.clear();
    const signal = this.#controller.signal;
    const invocation = this.#context.hub.invoke('SubscribeHealth', { subscriptionId: id });
    this.#registration = invocation;
    let result: unknown;
    try {
      result = await raceAbort(invocation, signal);
    } catch (error) {
      // The gateway refused, or the connection failed: it holds nothing under this ID.
      if (!signal.aborted) this.#id = '';
      throw error;
    }
    throwIfAborted(signal);
    const ack = reader.object(result, '$');
    reader.boolean(ack, 'accepted', '$');
    if (ack['accepted'] !== true) this.#id = '';
    if (ack['accepted'] !== true || ack['subscriptionId'] !== id || ack['gatewaySessionId'] !== session)
      reader.fail('$', 'unexpected acknowledgement');
    reader.int64(ack, 'generation', '$');
    const generation = reader.string(ack, 'generation', '$');
    if (BigInt(generation) <= 0n) reader.fail('$.generation', 'expected a positive generation');
    this.#generation = generation;
    this.state = 'live';
    const early = this.#early.get(generation);
    this.#early.clear();
    if (early) this.#accept(early);
  }

  interrupt(): void {
    if (this.#release) {
      this.#detached.abort();
      return;
    }
    this.#controller.abort(new MoavConnectionError('The real-time connection was lost.'));
    this.#controller = new AbortController();
    this.#id = '';
    this.state = 'interrupted';
  }

  restore(id: string, session: string): void {
    if (this.#release) return;
    this.interrupt();
    this.state = 'recovering';
    const signal = this.#controller.signal;
    void this.start(id, session)
      .then(() => this.#reconcile(signal))
      .catch((error: unknown) => {
        if (!signal.aborted) this.fail(error);
      });
  }

  /** The connection ended for good: an `error` faults the handle, otherwise it closes. */
  detach(error?: Error): void {
    this.#detached.abort();
    if (error) this.fail(error);
    else void this.dispose();
  }

  fail(error: unknown): void {
    if (this.#release) return;
    this.error = error;
    this.state = 'faulted';
    void this.dispose();
  }

  unsubscribe(): Promise<void> {
    return this.dispose();
  }

  dispose(): Promise<void> {
    if (!this.#release) {
      if (this.state !== 'faulted') this.state = 'closed';
      this.#controller.abort(this.error);
      this.#next = undefined;
      this.#context.hub.off('HealthChanged', this.#changed);
      this.#signal?.removeEventListener('abort', this.#abort);
      this.#close(this.state === 'faulted' ? { state: 'faulted', error: this.error } : { state: 'closed' });
      const worker = this.#unregister().finally(this.#context.remove);
      this.#release = new Promise<void>((resolve) => {
        const timer = scheduleTimeout(resolve, this.#context.timeoutMs);
        void worker.then(() => {
          clearTimeout(timer);
          resolve();
        });
      });
    }
    return this.#release;
  }

  #abort = (): void => {
    void this.dispose();
  };

  #changed = (payload: unknown): void => {
    if (!this.#id || envelopeSubscriptionId(payload) !== this.#id) return;
    try {
      const change = validateHealthChanged(payload);
      if (change.gatewaySessionId !== this.#session) return;
      if (this.#generation === undefined) {
        // Bound the latest snapshots retained while waiting for the gateway's generation.
        if (this.#early.size >= 8 && !this.#early.has(change.generation))
          reader.fail('$.generation', 'too many health generations before acknowledgement');
        this.#early.set(change.generation, change.health);
      } else if (this.#generation === change.generation) this.#accept(change.health);
    } catch (error) {
      this.fail(error);
    }
  };

  #accept(health: SystemHealth): void {
    this.#events++;
    this.#offer(health);
  }

  /** A hub event that arrives during the read is at least as new, so the read is then dropped. */
  async #reconcile(signal: AbortSignal): Promise<void> {
    const events = this.#events;
    for (let failures = 1; events === this.#events; failures++) {
      try {
        const health = await this.#context.read(signal);
        if (!signal.aborted && events === this.#events) this.#offer(health);
        return;
      } catch (error) {
        throwIfAborted(signal);
        this.#context.logger?.warn?.(`moav: reading health to reconcile a restored subscription failed: ${error}`);
        const transient =
          error instanceof MoavConnectionError || (error instanceof MoavApiError && isRetryableStatus(error.status));
        // Events still keep the handle current.
        if (!transient) return;
      }
      await delay(retryDelay(failures), signal);
    }
  }

  #offer(health: SystemHealth): void {
    this.#next = health;
    if (!this.#delivering) void this.#deliver();
  }

  async #deliver(): Promise<void> {
    this.#delivering = true;
    // Never run consumer code inside the hub's event dispatch.
    await Promise.resolve();
    while (this.#next && !this.#release) {
      const health = this.#next;
      this.#next = undefined;
      if (this.current && sameHealth(this.current, health)) continue;
      this.current = health;
      try {
        await this.#callback(health);
      } catch (error) {
        this.#context.logger?.error?.(`moav: health callback failed: ${error}`);
      }
    }
    this.#delivering = false;
  }

  async #unregister(): Promise<void> {
    const id = this.#id;
    const signal = this.#detached.signal;
    if (!id || signal.aborted) return;
    // Unsubscribing before the gateway answered could leave a late registration behind.
    const answered = await raceAbort(Promise.resolve(this.#registration), signal).then(
      (ack) => !(typeof ack === 'object' && ack !== null && 'accepted' in ack && ack.accepted === false),
      () => false,
    );
    if (!answered) return;
    for (let backoff = 100; !signal.aborted; backoff = Math.min(5000, backoff * 2)) {
      try {
        // False confirms that nothing is registered under the ID.
        if (typeof (await raceAbort(this.#context.hub.invoke('Unsubscribe', id), signal)) === 'boolean') return;
      } catch {
        // Retry while this connection still owns the registration.
      }
      await delay(backoff, signal).catch(() => undefined);
    }
  }
}
