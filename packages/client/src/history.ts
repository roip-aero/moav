import { abortReason, linkSignals, raceAbort, scheduleTimeout, throwIfAborted } from './abort.js';
import type { CallOptions } from './client.js';
import { MoavProtocolError } from './errors.js';
import type { RestTransport, RestRequest } from './http.js';
import type { ObservationInspector } from './subscription.js';
import type {
  SignalHistoryQuery,
  ReportHistoryQuery,
  SignalHistoryPage,
  ReportHistoryPage,
  RecoveryQuery,
  ReceiptRange,
  HistoryPosition,
  ExportRequest,
} from './types.js';
import * as validate from './history-validation.js';
import { ExportCheck } from './export-check.js';

export class HistoryClient {
  readonly #waiting = new Set<() => void>();
  #active = 0;
  constructor(
    private readonly rest: RestTransport,
    private readonly lifetime: AbortSignal,
    private readonly inspect: ObservationInspector,
  ) {}
  async #acquire(signal: AbortSignal) {
    throwIfAborted(signal);
    if (this.#active < 4) {
      this.#active++;
      return;
    }
    await new Promise<void>((resolve, reject) => {
      const start = () => {
        signal.removeEventListener('abort', cancel);
        resolve();
      };
      const cancel = () => {
        this.#waiting.delete(start);
        reject(abortReason(signal));
      };
      this.#waiting.add(start);
      signal.addEventListener('abort', cancel, { once: true });
    });
  }
  #release() {
    const next = this.#waiting.values().next().value;
    if (next) {
      this.#waiting.delete(next);
      next();
    } else this.#active--;
  }
  async #read(path: string, options: CallOptions, body?: unknown, query?: RestRequest['query']) {
    const link = linkSignals(options.signal, this.lifetime);
    try {
      await this.#acquire(link.signal);
      try {
        throwIfAborted(link.signal);
        return (
          await raceAbort(
            this.rest.send({
              method: body ? 'POST' : 'GET',
              path: 'history/' + path,
              body,
              ...(query ? { query } : {}),
              idempotent: true,
              signal: link.signal,
            }),
            link.signal,
          )
        ).body;
      } finally {
        this.#release();
      }
    } finally {
      link.dispose();
    }
  }
  async signals(query: SignalHistoryQuery, options: CallOptions = {}) {
    return validate.page(
      await this.#read('signals/query', options, query),
      query,
      false,
      this.inspect,
    ) as SignalHistoryPage;
  }
  async reports(query: ReportHistoryQuery, options: CallOptions = {}) {
    return validate.page(
      await this.#read('reports/query', options, query),
      query,
      true,
      this.inspect,
    ) as ReportHistoryPage;
  }
  signalPages(query: SignalHistoryQuery, options: CallOptions = {}) {
    return pages(query.cursor, (cursor) => this.signals({ ...query, ...(cursor ? { cursor } : {}) }, options));
  }
  reportPages(query: ReportHistoryQuery, options: CallOptions = {}) {
    return pages(query.cursor, (cursor) => this.reports({ ...query, ...(cursor ? { cursor } : {}) }, options));
  }
  async availability(range?: ReceiptRange, options: CallOptions = {}) {
    return validate.availability(await this.#read('availability', options, undefined, range));
  }
  async parent(ref: string, options: CallOptions = {}) {
    if (!ref.trim() || ref === '.' || ref === '..') throw new TypeError('Expected an observation reference');
    return validate.parent(await this.#read('reports/' + encodeURIComponent(ref), options), ref, this.inspect);
  }
  async recovery(query: RecoveryQuery, options: CallOptions = {}) {
    return validate.recovery(await this.#read('recovery/query', options, query), query, this.inspect);
  }
  async *recoveryPages(query: RecoveryQuery, options: CallOptions = {}) {
    let q = query;
    const seen = new Set([q.after.token]);
    for (;;) {
      const page = await this.recovery(q, options);
      for (const item of page.items) {
        if (seen.has(item.position.token)) throw new MoavProtocolError('recovery', 'items', 'repeated checkpoint');
        seen.add(item.position.token);
      }
      yield page;
      if (!page.hasMore) return;
      const last = page.items.at(-1);
      if (!last) throw new MoavProtocolError('recovery', 'items', 'missing checkpoint');
      q = { ...q, after: last.position, through: page.through };
    }
  }
  /** Write chunks to temporary storage. Commit only after successful iterator completion. */
  async *export(query: ExportRequest, options: CallOptions = {}): AsyncGenerator<Uint8Array> {
    const timeout = new AbortController();
    const link = linkSignals(options.signal, this.lifetime, timeout.signal);
    const { signal } = link;
    let held = false;
    let reader: ReadableStreamDefaultReader<Uint8Array> | undefined;
    const cleanup = () => {
      signal.removeEventListener('abort', cleanup);
      if (held) {
        held = false;
        this.#release();
      }
      void reader?.cancel().catch(() => undefined);
      link.dispose();
    };
    const timed = async <T>(work: Promise<T>) => {
      const timer = scheduleTimeout(() => timeout.abort(), this.rest.timeout);
      try {
        return await raceAbort(work, signal);
      } finally {
        clearTimeout(timer);
      }
    };
    try {
      await this.#acquire(signal);
      held = true;
      throwIfAborted(signal);
      signal.addEventListener('abort', cleanup, { once: true });
      const response = await timed(this.rest.download(query, signal));
      reader = response.body?.getReader();
      if (!reader) throw new MoavProtocolError('export', '$', 'missing body');
      const check = new ExportCheck(query.format, response.headers);
      for (;;) {
        throwIfAborted(signal);
        const { value, done } = await timed(reader.read());
        if (done) {
          await timed(check.finish());
          return;
        }
        check.push(value);
        yield value;
      }
    } finally {
      cleanup();
    }
  }
}
async function* pages<P extends SignalHistoryPage | ReportHistoryPage>(
  cursor: string | undefined,
  read: (cursor: string | undefined) => Promise<P>,
) {
  const seen = new Set<string>();
  let boundary: HistoryPosition | undefined;
  for (;;) {
    if (cursor) seen.add(cursor);
    const page = await read(cursor);
    boundary ??= page.metadata.committedPosition;
    if (!validate.same(boundary, page.metadata.committedPosition) || (page.nextCursor && seen.has(page.nextCursor)))
      throw new MoavProtocolError('history', 'nextCursor', 'inconsistent pagination');
    yield page;
    cursor = page.nextCursor;
    if (!cursor) return;
  }
}
