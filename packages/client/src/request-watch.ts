import type { CommunicationClient } from './client.js';
import type { HubConnectionLike } from './hub.js';
import { Reader, envelopeSubscriptionId } from './validate.js';
import { event, positive, readError, type RequestDetail } from './requests.js';
import { MoavApiError, MoavConnectionError, MoavSubscriptionError } from './errors.js';
import { isRetryableStatus } from './http.js';
import { delay, scheduleTimeout, raceAbort, throwIfAborted } from './abort.js';

export type RequestFilter =
  { readonly requestIds: readonly string[] } | { readonly correlationIds: readonly string[] } | { readonly all: true };
export interface RequestWatch {
  readonly state: 'pending' | 'live' | 'interrupted' | 'recovering' | 'closed' | 'faulted';
  readonly error: unknown;
  dispose(): Promise<void>;
}
const reader = new Reader('Request subscription');
/** Attempts per read of a periodic scan, on top of the transport's own retries within each attempt. */
const PERIODIC_SCAN_ATTEMPTS = 3;
/** Retries `read` with backoff on transient REST failures; the last typed error is thrown once attempts run out. */
async function retryTransient<T>(read: () => Promise<T>, signal: AbortSignal): Promise<T> {
  for (let attempt = 1, backoff = 100; ; attempt++, backoff *= 2) {
    try {
      return await read();
    } catch (error) {
      const transient =
        error instanceof MoavConnectionError || (error instanceof MoavApiError && isRetryableStatus(error.status));
      if (!transient || attempt >= PERIODIC_SCAN_ATTEMPTS) throw error;
    }
    await delay(backoff, signal);
  }
}
export class Watch implements RequestWatch {
  state: RequestWatch['state'] = 'pending';
  error: unknown;
  readonly #seen = new Map<string, { revision: bigint; terminal: boolean }>();
  #controller = new AbortController();
  #id = '';
  #generation = '';
  #session = '';
  #sequence = 0n;
  #completedSinceScan = 0;
  /** The requested scan is the periodic one, so a transient read failure must not fault a healthy watch. */
  #periodic = false;
  #busy = false;
  #scan = false;
  readonly #pending = new Set<string>();
  #release: Promise<void> | undefined;
  #registration: Promise<unknown> | undefined;
  readonly #filter: RequestFilter;
  constructor(
    private client: CommunicationClient,
    private hub: HubConnectionLike,
    filter: RequestFilter,
    private callback: (value: RequestDetail) => void | Promise<void>,
    private timeout: number,
    private remove: () => void,
    private signal?: AbortSignal,
  ) {
    const requestIds = 'requestIds' in filter && filter.requestIds.length ? filter.requestIds : undefined;
    const correlationIds =
      'correlationIds' in filter && filter.correlationIds.length ? filter.correlationIds : undefined;
    const all = 'all' in filter && filter.all === true;
    if (Number(!!requestIds) + Number(!!correlationIds) + Number(all) !== 1)
      throw new RangeError('Exactly one nonempty request filter is required.');
    this.#filter = requestIds
      ? { requestIds: [...requestIds] }
      : correlationIds
        ? { correlationIds: [...correlationIds] }
        : { all: true };
    hub.on('RequestChanged', this.#changed);
    hub.on('DeliveryGap', this.#gap);
    signal?.addEventListener('abort', this.#abort, { once: true });
  }
  #abort = () => {
    void this.dispose().catch(() => undefined);
  };
  async start(id: string, session: string) {
    this.#id = id;
    this.#session = session;
    this.#generation = '';
    this.#sequence = 0n;
    const signal = this.#controller.signal;
    const invocation = this.hub.invoke('SubscribeRequests', { ...this.#filter, subscriptionId: id });
    this.#registration = invocation;
    const ack = reader.object(await raceAbort(invocation, signal), '$');
    throwIfAborted(signal);
    if (ack['subscriptionId'] !== id || ack['gatewaySessionId'] !== session)
      reader.fail('$', 'unexpected acknowledgement');
    positive(ack, 'generation');
    reader.boolean(ack, 'accepted', '$');
    if (!ack['accepted']) {
      this.#id = '';
      const error = readError(ack['error'], '$.error');
      throw new MoavSubscriptionError(error.code, error.message, id);
    }
    this.#generation = ack['generation'] as string;
    this.state = 'live';
    // The registration precedes this scan. Any notification before the invocation returned is covered by it.
    this.#scan = true;
    await this.#drain();
    throwIfAborted(signal);
  }
  readonly #ended = new AbortController();
  detach() {
    this.#ended.abort();
    this.remove();
    void this.dispose();
  }
  interrupt() {
    if (this.#release) {
      this.detach();
      return;
    }
    this.#controller.abort();
    this.#controller = new AbortController();
    this.#id = '';
    this.#pending.clear();
    this.#busy = false;
    this.#periodic = false;
    this.state = 'interrupted';
  }
  restore(id: string, session: string) {
    this.interrupt();
    this.state = 'recovering';
    const signal = this.#controller.signal;
    void this.start(id, session).catch((error: unknown) => {
      if (!signal.aborted) this.fail(error);
    });
  }
  #gap = (payload: unknown) => {
    if (this.#id && envelopeSubscriptionId(payload) === this.#id)
      this.fail(new MoavSubscriptionError('DELIVERY_GAP', 'Request watch closed by gateway', this.#id));
  };
  #changed = (payload: unknown) => {
    if (this.state !== 'live' || envelopeSubscriptionId(payload) !== this.#id) return;
    try {
      const o = event(payload, '$');
      if (o['gatewaySessionId'] !== this.#session || o['generation'] !== this.#generation) return;
      positive(o, 'batchSequence');
      reader.string(o, 'operationId', '$');
      reader.optionalString(o, 'correlationId', '$');
      const sequence = BigInt(o['batchSequence'] as string);
      if (sequence > this.#sequence + 1n) this.#scan = true;
      if (sequence > this.#sequence) this.#sequence = sequence;
      const id = o['requestId'] as string;
      if (this.#matches(id, o['correlationId']) && this.#newer(id, o['revision'] as string)) {
        // Coalesce bursts into an authoritative scan instead of growing an unlimited notification queue.
        if (this.#pending.size >= 500) this.#scan = true;
        if (!this.#scan) this.#pending.add(id);
      }
      void this.#drain();
    } catch (error) {
      this.fail(error);
    }
  };
  #matches(id: string, correlation: unknown) {
    const f = this.#filter;
    if ('requestIds' in f) return f.requestIds.includes(id);
    if ('correlationIds' in f) return typeof correlation === 'string' && f.correlationIds.includes(correlation);
    return true;
  }
  #newer(id: string, revision: string) {
    const prev = this.#seen.get(id);
    return !prev || (!prev.terminal && prev.revision < BigInt(revision));
  }
  async #read(id: string, signal: AbortSignal, retry = false) {
    let value: RequestDetail;
    const get = () => this.client.getRequest(id, { signal });
    try {
      // Only the REST read is retried: a callback failure still faults the watch.
      value = await (retry ? retryTransient(get, signal) : get());
    } catch (error) {
      if (error instanceof MoavApiError && error.status === 404) return;
      throw error;
    }
    throwIfAborted(signal);
    if (!this.#matches(id, value.correlationId) || !this.#newer(id, value.revision)) return;
    this.#seen.set(id, { revision: BigInt(value.revision), terminal: !!value.outcome });
    await this.callback(value);
  }
  async #snapshot(signal: AbortSignal, retry: boolean) {
    const f = this.#filter;
    if ('requestIds' in f) {
      for (const id of f.requestIds) await this.#read(id, signal);
      return;
    }
    // Only a complete scan of every page and selector can prove a terminal record has expired.
    const missing = new Set<string>();
    for (const [id, entry] of this.#seen) if (entry.terminal) missing.add(id);
    for (const correlationId of 'correlationIds' in f ? f.correlationIds : [undefined]) {
      let cursor: string | undefined;
      const cursors = new Set<string>();
      do {
        const list = () =>
          this.client.listRequests({
            signal,
            ...(cursor ? { cursor } : {}),
            ...(correlationId ? { correlationId } : {}),
          });
        const page = await (retry ? retryTransient(list, signal) : list());
        for (const item of page.items) {
          missing.delete(item.requestId);
          if (this.#matches(item.requestId, item.correlationId) && this.#newer(item.requestId, item.revision))
            await this.#read(item.requestId, signal, retry);
        }
        cursor = page.hasMore ? page.nextCursor : undefined;
        if (cursor) {
          if (cursors.has(cursor)) reader.fail('$.nextCursor', 'repeated cursor');
          cursors.add(cursor);
        }
      } while (cursor);
    }
    throwIfAborted(signal);
    for (const id of missing) this.#seen.delete(id);
    this.#completedSinceScan = 0;
  }
  async #drain() {
    if (this.#busy) return;
    this.#busy = true;
    const signal = this.#controller.signal;
    try {
      while (!signal.aborted) {
        if (this.#scan) {
          this.#scan = false;
          this.#pending.clear();
          const periodic = this.#periodic;
          this.#periodic = false;
          await this.#snapshot(signal, periodic);
          continue;
        }
        const id = this.#pending.values().next().value;
        if (!id) break;
        this.#pending.delete(id);
        await this.#read(id, signal);
        // A continuously connected dashboard may never encounter a gap or reconnect.
        if (
          !signal.aborted &&
          !('requestIds' in this.#filter) &&
          this.#seen.get(id)?.terminal &&
          ++this.#completedSinceScan >= 500
        )
          this.#scan = this.#periodic = true;
      }
    } catch (error) {
      if (!signal.aborted) this.fail(error);
    } finally {
      if (!signal.aborted) this.#busy = false;
    }
  }
  fail(error: unknown) {
    this.error = error;
    this.state = 'faulted';
    this.#abort();
  }
  dispose() {
    if (!this.#release) {
      if (this.state !== 'faulted') this.state = 'closed';
      this.#controller.abort(this.error);
      this.hub.off('RequestChanged', this.#changed);
      this.hub.off('DeliveryGap', this.#gap);
      this.signal?.removeEventListener('abort', this.#abort);
      this.#seen.clear();
      this.#pending.clear();
      const worker = this.#unregister().finally(this.remove);
      this.#release = new Promise<void>((resolve) => {
        const timer = scheduleTimeout(resolve, this.timeout);
        void worker.then(() => {
          clearTimeout(timer);
          resolve();
        });
      });
    }
    return this.#release;
  }
  async #unregister() {
    const id = this.#id;
    if (!id) return;
    // An abort can race registration. Unsubscribing before acceptance could leave a late registration behind.
    const signal = this.#ended.signal;
    const ack = await raceAbort(Promise.resolve(this.#registration), signal).catch(() => undefined);
    if (ack && typeof ack === 'object' && 'accepted' in ack && ack.accepted === false) return;
    for (let backoff = 100; !signal.aborted; backoff = Math.min(5000, backoff * 2)) {
      try {
        const removed = await raceAbort(this.hub.invoke('Unsubscribe', id), signal);
        // False confirms that a previous attempt already removed the registration.
        if (typeof removed === 'boolean') return;
      } catch {
        // Retry while this connection generation still owns the registration.
      }
      await delay(backoff, signal).catch(() => undefined);
    }
  }
}
