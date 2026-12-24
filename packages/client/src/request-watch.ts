import type { CommunicationClient } from './client.js';
import type { HubConnectionLike } from './hub.js';
import { Reader, envelopeSubscriptionId } from './validate.js';
import { event, positive, readError, type RequestDetail } from './requests.js';
import { MoavApiError, MoavSubscriptionError } from './errors.js';
import { raceAbort, throwIfAborted } from './abort.js';

export type RequestFilter =
  { readonly requestIds: readonly string[] } | { readonly correlationIds: readonly string[] } | { readonly all: true };
export interface RequestWatch {
  readonly state: 'pending' | 'live' | 'interrupted' | 'recovering' | 'closed' | 'faulted';
  readonly error: unknown;
  dispose(): Promise<void>;
}
const reader = new Reader('Request subscription');
export class Watch implements RequestWatch {
  state: RequestWatch['state'] = 'pending';
  error: unknown;
  readonly #seen = new Map<string, { revision: bigint; terminal: boolean }>();
  #controller = new AbortController();
  #id = '';
  #generation = '';
  #session = '';
  #sequence = 0n;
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
    private callback: (value: RequestDetail) => void,
    private remove: () => void,
    private signal?: AbortSignal,
  ) {
    this.#filter = structuredClone(filter);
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
  interrupt() {
    this.#controller.abort();
    this.#controller = new AbortController();
    this.#id = '';
    this.#pending.clear();
    this.#busy = false;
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
  async #read(id: string, signal: AbortSignal) {
    let value: RequestDetail;
    try {
      value = await this.client.getRequest(id, { signal });
    } catch (error) {
      if (error instanceof MoavApiError && error.status === 404) return;
      throw error;
    }
    throwIfAborted(signal);
    if (!this.#matches(id, value.correlationId) || !this.#newer(id, value.revision)) return;
    this.#seen.set(id, { revision: BigInt(value.revision), terminal: !!value.outcome });
    this.callback(value);
  }
  async #snapshot(signal: AbortSignal) {
    const f = this.#filter;
    if ('requestIds' in f) {
      for (const id of f.requestIds) await this.#read(id, signal);
      return;
    }
    for (const correlationId of 'correlationIds' in f ? f.correlationIds : [undefined]) {
      let cursor: string | undefined;
      const cursors = new Set<string>();
      do {
        const page = await this.client.listRequests({
          signal,
          ...(cursor ? { cursor } : {}),
          ...(correlationId ? { correlationId } : {}),
        });
        for (const item of page.items) {
          if (this.#matches(item.requestId, item.correlationId) && this.#newer(item.requestId, item.revision))
            await this.#read(item.requestId, signal);
        }
        cursor = page.hasMore ? page.nextCursor : undefined;
        if (cursor) {
          if (cursors.has(cursor)) reader.fail('$.nextCursor', 'repeated cursor');
          cursors.add(cursor);
        }
      } while (cursor);
    }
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
          await this.#snapshot(signal);
          continue;
        }
        const id = this.#pending.values().next().value;
        if (!id) break;
        this.#pending.delete(id);
        await this.#read(id, signal);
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
      this.remove();
      this.#seen.clear();
      this.#pending.clear();
      this.#release = this.#unregister();
    }
    return this.#release;
  }
  async #unregister() {
    const id = this.#id;
    if (!id) return;
    // An abort can race registration. Unsubscribing before acceptance could leave a late registration behind.
    const ack = await this.#registration?.catch(() => undefined);
    if (ack && typeof ack === 'object' && 'accepted' in ack && ack.accepted === false) return;
    const removed = await this.hub.invoke('Unsubscribe', id);
    if (typeof removed !== 'boolean') reader.fail('$', 'expected boolean Unsubscribe response');
  }
}
