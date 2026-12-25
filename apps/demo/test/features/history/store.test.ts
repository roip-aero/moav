import { MoavApiError } from '@moav/client';
import type { CallOptions, ExportRequest, SignalHistoryPage, SignalHistoryQuery } from '@moav/client';
import type * as Sdk from '@moav/client';
import { createPinia, setActivePinia } from 'pinia';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { streamOptions } from '../../../src/features/history/model';
import type { StreamOption } from '../../../src/features/history/model';
import { useHistoryStore } from '../../../src/features/history/store';
import { useInvestigationStore } from '../../../src/stores/investigation';
import { useSessionStore } from '../../../src/stores/session';
import { CATALOG } from '../../catalog-fixture';
import { at, item, page } from './fixtures';

const history = vi.hoisted(() => ({
  signals: vi.fn<(query: SignalHistoryQuery, options?: CallOptions) => Promise<SignalHistoryPage>>(),
  availability: vi.fn(),
  parent: vi.fn(),
  export: vi.fn<(request: ExportRequest, options: CallOptions) => AsyncIterable<Uint8Array>>(),
}));

vi.mock('@moav/client', async (importOriginal) => {
  const { FakeClient } = await import('../../stores/fake-client');
  class HistoryFake extends FakeClient {
    readonly history = history;
  }
  return { ...(await importOriginal<typeof Sdk>()), CommunicationClient: HistoryFake };
});

const [first, second] = streamOptions(CATALOG) as [StreamOption, StreamOption];

async function setup() {
  setActivePinia(createPinia());
  const session = useSessionStore();
  const store = useHistoryStore();
  await session.start({ baseUrl: 'http://test' });
  useInvestigationStore().set({
    streams: [first.key, second.key],
    interval: { from: at(0), to: at(30) },
  });
  store.applyContext();
  return { session, store };
}

beforeEach(() => {
  vi.resetAllMocks();
});

describe('history queries', () => {
  it('is prefilled from the shared investigation context', async () => {
    const { store } = await setup();
    expect(store.form.selected).toEqual([first.value, second.value]);
    expect([store.form.from, store.form.to]).toEqual([at(0), at(30)]);
    expect(store.queryProblem).toBeNull();
  });

  it('pages raw observations only when asked', async () => {
    const { store } = await setup();
    history.signals
      .mockResolvedValueOnce(page({ items: [item(1, 1)] }, { hasMore: true, nextCursor: 'next' }))
      .mockResolvedValueOnce(page({ items: [item(2, 2)] }));
    await store.run();
    expect(history.signals).toHaveBeenCalledTimes(1);
    expect(store.result?.rows).toHaveLength(1);
    await store.loadMore();
    expect(history.signals.mock.calls[1]?.[0]).toMatchObject({ cursor: 'next', limit: 200 });
    expect(store.result?.rows.map((r) => r.observation.value)).toEqual([1, 2]);
    expect(store.result?.nextCursor).toBeUndefined();
  });

  it('keeps the rows and says why when loading more fails', async () => {
    const { store } = await setup();
    history.signals
      .mockResolvedValueOnce(page({ items: [item(1, 1)] }, { hasMore: true, nextCursor: 'next' }))
      .mockRejectedValueOnce(new MoavApiError(410, { code: 'CURSOR_EXPIRED' }));
    await store.run();
    await store.loadMore();
    expect(store.result?.rows).toHaveLength(1);
    expect(store.moreFailure?.kind).toBe('cursor');
  });

  it('ignores the answer to a replaced query', async () => {
    const { store } = await setup();
    let answer: (value: SignalHistoryPage) => void = () => undefined;
    history.signals
      .mockReturnValueOnce(new Promise((resolve) => (answer = resolve)))
      .mockResolvedValueOnce(page({ items: [item(2, 2)] }));
    const stale = store.run();
    await store.run();
    answer(page({ items: [item(1, 1)] }));
    await stale;
    expect(store.result?.rows.map((r) => r.observation.value)).toEqual([2]);
    expect(history.signals.mock.calls[0]?.[1]?.signal?.aborted).toBe(true);
  });

  it('zooms to raw observations of a bucket range and back', async () => {
    const { store } = await setup();
    history.signals.mockResolvedValue(page());
    store.form.mode = 'numericBuckets';
    await store.zoom(at(1), at(2));
    expect(history.signals.mock.calls[0]?.[0]).toMatchObject({ mode: 'raw', from: at(1), to: at(2) });
    await store.zoomBack();
    expect([store.form.mode, store.form.from, store.form.to]).toEqual(['numericBuckets', at(0), at(30)]);
  });

  it('takes over the time basis of a handed-over interval', async () => {
    const { store } = await setup();
    store.form.timeBasis = 'source';
    useInvestigationStore().set({ interval: { from: at(1), to: at(2), timeBasis: 'received' } });
    store.applyContext();
    expect(store.form.timeBasis).toBe('received');
  });

  it('zooms with the query that produced the buckets, not with later edits of the form', async () => {
    const { store } = await setup();
    history.signals.mockResolvedValue(page());
    store.form.mode = 'numericBuckets';
    await store.run();
    const original = history.signals.mock.calls[0]?.[0];
    store.form.selected = [first.value];
    store.form.timeBasis = 'source';
    store.form.qualityPolicy = 'validOnly' as never;
    await store.zoom(at(1), at(2));
    const zoomed = history.signals.mock.calls[1]?.[0];
    expect(zoomed).toMatchObject({ mode: 'raw', from: at(1), to: at(2) });
    for (const member of ['streams', 'timeBasis', 'qualityPolicy'] as const) {
      expect(zoomed?.[member]).toEqual(original?.[member]);
    }
    expect(store.form.selected).toEqual([first.value, second.value]);
    await store.zoomBack();
    expect(history.signals.mock.calls[2]?.[0]).toEqual(original);
  });

  it('shows that history is disabled', async () => {
    const { store } = await setup();
    history.availability.mockRejectedValue(new MoavApiError(503, { code: 'HISTORY_DISABLED' }));
    await store.check();
    expect(store.blocked?.kind).toBe('disabled');
  });
});

describe('export', () => {
  async function* chunks(fail?: Error): AsyncGenerator<Uint8Array> {
    yield new Uint8Array([1, 2]);
    if (fail) {
      throw fail;
    }
    yield new Uint8Array([3]);
  }

  it('saves the file once the iterator has completed', async () => {
    const { store } = await setup();
    history.export.mockReturnValue(chunks());
    const save = vi.fn();
    await store.startExport('zip', save);
    expect(save).toHaveBeenCalledTimes(1);
    expect((save.mock.calls[0]?.[0] as Blob).size).toBe(3);
    expect(save.mock.calls[0]?.[1]).toMatch(/^history-.*\.zip$/);
    expect(history.export.mock.calls[0]?.[0]).toMatchObject({ format: 'zip', from: at(0), to: at(30) });
    expect(store.exporting).toMatchObject({ status: 'done', bytes: 3 });
  });

  it('saves nothing when the transfer fails', async () => {
    const { store } = await setup();
    history.export.mockReturnValue(chunks(new Error('incomplete export')));
    const save = vi.fn();
    await store.startExport('zip', save);
    expect(save).not.toHaveBeenCalled();
    expect(store.exporting.status).toBe('failed');
    expect(store.exporting.failure?.message).toContain('incomplete export');
  });

  it('saves nothing when cancelled, even if the iterator ends normally', async () => {
    const { store } = await setup();
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => (release = resolve));
    history.export.mockReturnValue(
      (async function* () {
        yield new Uint8Array([1]);
        await gate;
      })(),
    );
    const save = vi.fn();
    const running = store.startExport('csv', save);
    await vi.waitFor(() => expect(store.exporting.bytes).toBe(1));
    store.cancelExport();
    release();
    await running;
    expect(save).not.toHaveBeenCalled();
    expect(store.exporting.status).toBe('cancelled');
    expect(history.export.mock.calls[0]?.[1].signal?.aborted).toBe(true);
  });
});
