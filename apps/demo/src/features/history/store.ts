import { streamKeyToString } from '@moav/client';
import type {
  ExportRequest,
  HistoryClient,
  HistoryParent,
  SignalHistoryPage,
  SignalHistoryQuery,
  StreamKey,
} from '@moav/client';
import { defineStore } from 'pinia';
import { computed, reactive, ref, shallowRef } from 'vue';
import { useInvestigationStore } from '../../stores/investigation';
import type { TimeInterval } from '../../stores/investigation';
import { useSessionStore } from '../../stores/session';
import { EXPORT_FORMATS, collectExport, downloadFile, exportFileName } from './export';
import type { SaveFile } from './export';
import {
  MAX_ROWS,
  NO_FLAG_FILTERS,
  buildExportRequest,
  buildQuery,
  byTime,
  classifyFailure,
  csvAllowed,
  intervalProblem,
  modeProblem,
  pageIsEmpty,
  rawRows,
  streamOptions,
  transitionRows,
} from './model';
import type {
  Failure,
  FlagFilters,
  QualityChoice,
  QueryCriteria,
  QueryMode,
  Row,
  StreamOption,
  TimeChoice,
  TransitionRow,
} from './model';

export interface Result {
  readonly mode: QueryMode;
  readonly query: SignalHistoryQuery;
  readonly page: SignalHistoryPage;
  readonly empty: boolean;
  readonly rows: readonly Row[];
  readonly transitions: readonly TransitionRow[];
  readonly nextCursor: string | undefined;
  /** The form as it was when the query was run. */
  readonly criteria: QueryCriteria;
}

export interface ExportState {
  readonly status: 'idle' | 'running' | 'done' | 'cancelled' | 'failed';
  readonly bytes: number;
  readonly fileName?: string;
  readonly failure?: Failure;
}

export interface ParentState {
  readonly ref: string;
  readonly loading: boolean;
  readonly data?: HistoryParent;
  readonly failure?: Failure;
}

const NOT_CONNECTED: Failure = {
  kind: 'unavailable',
  title: 'Gateway unreachable',
  message: 'The application is not connected. Reconnect, then retry.',
  action: 'Retry',
};

export const useHistoryStore = defineStore('history', () => {
  const session = useSessionStore();
  const investigation = useInvestigationStore();

  const form = reactive({
    selected: [] as string[],
    from: '',
    to: '',
    timeBasis: 'received' as TimeChoice,
    mode: 'raw' as QueryMode,
    qualityPolicy: 'allObservations' as QualityChoice,
    flags: { ...NO_FLAG_FILTERS } as FlagFilters,
    bucketCount: 60,
  });

  const options = computed<readonly StreamOption[]>(() => (session.catalog ? streamOptions(session.catalog) : []));
  const selectedOptions = computed(() => options.value.filter((o) => form.selected.includes(o.value)));
  const inputProblem = computed(() =>
    selectedOptions.value.length === 0
      ? 'Pick at least one stream.'
      : intervalProblem(form.from.trim(), form.to.trim()),
  );
  const queryProblem = computed(() => inputProblem.value ?? modeProblem(selectedOptions.value, form.mode));
  const csvAvailable = computed(() => csvAllowed(selectedOptions.value));

  /** Why history cannot be used at all, as found by the last check. */
  const blocked = shallowRef<Failure | null>(null);
  const loading = ref(false);
  const loadingMore = ref(false);
  const result = shallowRef<Result | null>(null);
  const failure = shallowRef<Failure | null>(null);
  const moreFailure = shallowRef<Failure | null>(null);
  const parent = shallowRef<ParentState | null>(null);
  const exporting = shallowRef<ExportState>({ status: 'idle', bytes: 0 });
  /** The interval and mode to return to after zooming, and the rest of the query the zoom started from. */
  const zoomedFrom = shallowRef<(TimeInterval & { readonly mode: QueryMode; readonly query?: QueryCriteria }) | null>(
    null,
  );

  const full = computed(() => (result.value?.rows.length ?? 0) >= MAX_ROWS);

  let queryAbort: AbortController | undefined;
  let parentAbort: AbortController | undefined;
  let exportAbort: AbortController | undefined;
  let appliedStreams: readonly StreamKey[] | undefined;
  let appliedInterval: TimeInterval | null | undefined;
  let appliedRef: string | null = null;

  function history(): HistoryClient | undefined {
    return session.client()?.history;
  }

  function lastMinutes(minutes: number, now = Date.now()): void {
    form.from = new Date(now - minutes * 60_000).toISOString();
    // Never later than now: the recorder cannot vouch for coverage of the future.
    form.to = new Date(now).toISOString();
  }

  /** Takes over what another workspace put into the shared investigation context since the last call. */
  function applyContext(): void {
    if (investigation.streams !== appliedStreams) {
      appliedStreams = investigation.streams;
      if (appliedStreams.length) {
        form.selected = appliedStreams.map(streamKeyToString);
      }
    }
    if (investigation.interval !== appliedInterval) {
      appliedInterval = investigation.interval;
      if (appliedInterval) {
        form.from = appliedInterval.from;
        form.to = appliedInterval.to;
        form.timeBasis = appliedInterval.timeBasis ?? form.timeBasis;
        zoomedFrom.value = null;
      }
    }
    if (!form.from && !form.to) {
      lastMinutes(5);
    }
    if (investigation.observationRef !== appliedRef) {
      appliedRef = investigation.observationRef;
      if (appliedRef) {
        void openParent(appliedRef);
      }
    }
  }

  async function check(): Promise<void> {
    const client = history();
    if (!client) {
      return;
    }
    try {
      await client.availability();
      blocked.value = null;
    } catch (error) {
      const found = classifyFailure(error);
      blocked.value = found.kind === 'disabled' || found.kind === 'unavailable' ? found : null;
    }
  }

  function criteria(): QueryCriteria {
    return {
      streams: selectedOptions.value.map((o) => o.key),
      from: form.from.trim(),
      to: form.to.trim(),
      timeBasis: form.timeBasis,
      mode: form.mode,
      qualityPolicy: form.qualityPolicy,
      flags: { ...form.flags },
      bucketCount: form.bucketCount,
    };
  }

  function toResult(query: SignalHistoryQuery, wanted: QueryCriteria, page: SignalHistoryPage): Result {
    const { mode } = wanted;
    return {
      mode,
      query,
      criteria: wanted,
      page,
      empty: pageIsEmpty(page) && !page.hasMore,
      rows: mode === 'raw' ? rawRows(page) : [],
      transitions: mode === 'stateTransitions' ? transitionRows(page) : [],
      nextCursor: page.nextCursor,
    };
  }

  async function run(): Promise<void> {
    if (queryProblem.value) {
      return;
    }
    queryAbort?.abort();
    const abort = (queryAbort = new AbortController());
    result.value = null;
    failure.value = null;
    moreFailure.value = null;
    loadingMore.value = false;
    const client = history();
    if (!client) {
      failure.value = NOT_CONNECTED;
      return;
    }
    const wanted = criteria();
    const query = buildQuery(wanted);
    // Share the selection with the other workspaces, without reading it back as a new request.
    investigation.set({
      streams: wanted.streams,
      interval: { from: wanted.from, to: wanted.to, timeBasis: wanted.timeBasis },
    });
    appliedStreams = investigation.streams;
    appliedInterval = investigation.interval;
    loading.value = true;
    try {
      const page = await client.signals(query, { signal: abort.signal });
      if (queryAbort === abort) {
        result.value = toResult(query, wanted, page);
        blocked.value = null;
      }
    } catch (error) {
      if (queryAbort === abort) {
        failure.value = classifyFailure(error);
      }
    } finally {
      if (queryAbort === abort) {
        loading.value = false;
      }
    }
  }

  async function loadMore(): Promise<void> {
    const current = result.value;
    const client = history();
    const abort = queryAbort;
    if (!current?.nextCursor || !client || !abort || loadingMore.value || full.value) {
      return;
    }
    loadingMore.value = true;
    moreFailure.value = null;
    try {
      const page = await client.signals({ ...current.query, cursor: current.nextCursor }, { signal: abort.signal });
      if (queryAbort === abort) {
        result.value = {
          ...current,
          rows: [...current.rows, ...rawRows(page)].sort(byTime),
          nextCursor: page.nextCursor,
        };
      }
    } catch (error) {
      if (queryAbort === abort) {
        moreFailure.value = classifyFailure(error);
      }
    } finally {
      if (queryAbort === abort) {
        loadingMore.value = false;
      }
    }
  }

  /** Puts the streams and filters of an earlier query back into the form. */
  function restore(query: QueryCriteria): void {
    form.selected = query.streams.map(streamKeyToString);
    form.timeBasis = query.timeBasis;
    form.qualityPolicy = query.qualityPolicy;
    form.flags = { ...query.flags };
    form.bucketCount = query.bucketCount;
  }

  /** Re-queries raw observations of a bucket range (workflow 2). */
  async function zoom(from: string, to: string): Promise<void> {
    // The buckets belong to the query that produced them; the form may have been edited since.
    const query = result.value?.criteria;
    const before = query
      ? { from: query.from, to: query.to, mode: query.mode, query }
      : { from: form.from, to: form.to, mode: form.mode };
    if (query) restore(query);
    form.from = from;
    form.to = to;
    form.mode = 'raw';
    zoomedFrom.value = before;
    await run();
  }

  async function zoomBack(): Promise<void> {
    const before = zoomedFrom.value;
    if (!before) {
      return;
    }
    if (before.query) restore(before.query);
    form.from = before.from;
    form.to = before.to;
    form.mode = before.mode;
    zoomedFrom.value = null;
    await run();
  }

  async function openParent(observationRef: string): Promise<void> {
    parentAbort?.abort();
    const abort = (parentAbort = new AbortController());
    investigation.set({ observationRef });
    appliedRef = observationRef;
    const client = history();
    if (!client) {
      parent.value = { ref: observationRef, loading: false, failure: NOT_CONNECTED };
      return;
    }
    parent.value = { ref: observationRef, loading: true };
    try {
      const data = await client.parent(observationRef, { signal: abort.signal });
      if (parentAbort === abort) {
        parent.value = { ref: observationRef, loading: false, data };
      }
    } catch (error) {
      if (parentAbort === abort) {
        parent.value = { ref: observationRef, loading: false, failure: classifyFailure(error) };
      }
    }
  }

  function closeParent(): void {
    parentAbort?.abort();
    parentAbort = undefined;
    parent.value = null;
    investigation.set({ observationRef: null });
    appliedRef = null;
  }

  /** Transfers the current selection and saves it only when the transfer completed. */
  async function startExport(format: ExportRequest['format'], save: SaveFile = downloadFile): Promise<void> {
    if (inputProblem.value || exporting.value.status === 'running' || (format === 'csv' && !csvAvailable.value)) {
      return;
    }
    const client = history();
    if (!client) {
      exporting.value = { status: 'failed', bytes: 0, failure: NOT_CONNECTED };
      return;
    }
    const abort = (exportAbort = new AbortController());
    const request = buildExportRequest(criteria(), format);
    const fileName = exportFileName(request);
    exporting.value = { status: 'running', bytes: 0, fileName };
    let bytes = 0;
    try {
      const file = await collectExport(client.export(request, { signal: abort.signal }), {
        type: EXPORT_FORMATS[format].type,
        signal: abort.signal,
        onProgress: (received) => {
          bytes = received;
          if (exportAbort === abort && !abort.signal.aborted) {
            exporting.value = { status: 'running', bytes, fileName };
          }
        },
      });
      save(file, fileName);
      exporting.value = { status: 'done', bytes, fileName };
    } catch (error) {
      exporting.value = abort.signal.aborted
        ? { status: 'cancelled', bytes, fileName }
        : { status: 'failed', bytes, fileName, failure: classifyFailure(error) };
    }
  }

  function cancelExport(): void {
    exportAbort?.abort();
  }

  session.extend({
    onCatalog: () => {
      const known = new Set(options.value.map((o) => o.value));
      form.selected = form.selected.filter((value) => known.has(value));
    },
    onStopping: async () => {
      queryAbort?.abort();
      queryAbort = undefined;
      parentAbort?.abort();
      exportAbort?.abort();
      loading.value = false;
      loadingMore.value = false;
      return undefined;
    },
  });

  return {
    form,
    options,
    selectedOptions,
    inputProblem,
    queryProblem,
    csvAvailable,
    blocked,
    loading,
    loadingMore,
    result,
    failure,
    moreFailure,
    parent,
    exporting,
    zoomedFrom,
    full,
    lastMinutes,
    applyContext,
    check,
    run,
    loadMore,
    zoom,
    zoomBack,
    openParent,
    closeParent,
    startExport,
    cancelExport,
  };
});
