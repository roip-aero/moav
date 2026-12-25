// Discovery, live streaming, current state, history and one operation, using only the public exports of @moav/client.
import { MoavApiError } from '@moav/client';
import type {
  CommunicationClient,
  CurrentReportState,
  CurrentSignalState,
  HistoryParent,
  OperationDescriptor,
  ReportObservation,
  SignalObservation,
  Subscription,
} from '@moav/client';
import { reportStreams, selectOperation, selectStreams, signalStreams } from './selection.js';

export interface WalkthroughOptions {
  /** Capability of the operation to submit. Without it operations are only listed. */
  readonly operationCapability?: string | undefined;
  readonly operationInput?: unknown;
  /** Live batches to read from each subscription. */
  readonly batches?: number;
  readonly maxEntities?: number;
  readonly historyWindowMs?: number;
}

const PAGE_SIZE = 500;
const MAX_PAGES = 40;

/**
 * Every wait honours `signal`; give it a deadline. Subscriptions and request handles are released before this returns,
 * also on failure. The result is a JSON-serializable record of what was observed.
 */
export async function walkthrough(
  client: CommunicationClient,
  signal: AbortSignal,
  log: (message: string) => void,
  options: WalkthroughOptions = {},
) {
  const { batches = 3, maxEntities = 2, historyWindowMs = 300_000 } = options;
  const catalog = await client.getCatalog({ view: 'full', signal });
  const operations = await listOperations(client, signal);
  const selection = selectStreams(catalog, maxEntities);
  const signals = signalStreams(selection);
  const reports = reportStreams(selection);
  log(
    `Discovered ${catalog.signals.length} signals and ${operations.length} operations; ` +
      `reading report '${selection.report.id}'.`,
  );

  await client.connect({ signal });
  const signalStream = await readBatches<SignalObservation, CurrentSignalState>(
    await client.subscribeSignals({ streams: signals, delivery: 'everyObservation', signal }),
    batches,
    signal,
  );
  const reportStream = await readBatches<ReportObservation, CurrentReportState>(
    await client.subscribeReports({ streams: reports, signal }),
    batches,
    signal,
  );
  log(`Streamed ${signalStream.live.length} signal and ${reportStream.live.length} report observations.`);

  const currentSignals = await client.queryCurrentSignals(signals, { signal });
  const currentReports = await client.queryCurrentReports(reports, { signal });

  // Recording is asynchronous: wait until everything seen above can be read back before querying the history.
  const seen = new Set<string>();
  for (const item of [...reportStream.live, ...signalStream.live]) seen.add(item.observationRef);
  for (const item of [...currentReports.items, ...currentSignals.items]) {
    if (item.latest) seen.add(item.latest.observationRef);
  }
  let parent: HistoryParent | undefined;
  for (const reference of seen) parent = await waitForParent(client, reference, signal);

  const now = Date.now();
  const range = {
    from: new Date(now - historyWindowMs).toISOString(),
    to: new Date(now + 1000).toISOString(),
    timeBasis: 'effective' as const,
    limit: PAGE_SIZE,
  };
  // Signals first: the later report query then holds the parent of every signal, also when data arrives between.
  const signalHistory = await readHistory((cursor) =>
    client.history.signals({ ...range, streams: signals, ...(cursor ? { cursor } : {}) }, { signal }),
  );
  const reportHistory = await readHistory((cursor) =>
    client.history.reports({ ...range, streams: reports, ...(cursor ? { cursor } : {}) }, { signal }),
  );
  log(`Read ${reportHistory.length} report and ${signalHistory.length} signal history items.`);

  let operation = null;
  if (options.operationCapability) {
    const chosen = selectOperation(catalog, operations, selection.report.providerId, options.operationCapability);
    // One key per logical submission: the SDK reuses it for every retry of this request.
    const handle = await client.submit(
      {
        providerId: chosen.operation.providerId,
        operationId: chosen.operation.id,
        operationVersion: chosen.operation.version,
        idempotencyKey: globalThis.crypto.randomUUID(),
        input: options.operationInput ?? {},
        ...(chosen.entityId ? { entityId: chosen.entityId } : {}),
      },
      { signal },
    );
    try {
      operation = await handle.wait({ signal });
      log(`Operation '${chosen.operation.id}' finished: ${operation.status}.`);
    } finally {
      handle.dispose();
    }
  } else {
    log('No operation capability given; not running an operation.');
  }

  return {
    discovery: { catalog, operations },
    selection: {
      providerId: selection.report.providerId,
      reportId: selection.report.id,
      entityIds: selection.entityIds,
      signalIds: selection.signals.map((item) => item.id),
    },
    streams: {
      signalSnapshot: signalStream.snapshot,
      signals: signalStream.live,
      reportSnapshot: reportStream.snapshot,
      reports: reportStream.live,
    },
    current: { signals: currentSignals.items, reports: currentReports.items },
    history: {
      reports: reportHistory,
      signals: signalHistory,
      parent: parent && {
        observationRef: parent.item.report.observationRef,
        reportId: parent.definition.id,
        schemaId: parent.schema.schemaId,
        schemaVersion: parent.schema.version,
      },
    },
    operation,
  };
}

async function listOperations(client: CommunicationClient, signal: AbortSignal): Promise<OperationDescriptor[]> {
  const operations: OperationDescriptor[] = [];
  let cursor: string | undefined;
  do {
    const page = await client.getOperations({ signal, ...(cursor ? { cursor } : {}) });
    operations.push(...page.items);
    cursor = page.hasMore ? (page.nextCursor ?? undefined) : undefined;
  } while (cursor);
  return operations;
}

/** Reads `count` live batches, then releases the subscription. */
async function readBatches<O, S>(
  subscription: Subscription<{ readonly observations: readonly O[] }, S, unknown>,
  count: number,
  signal: AbortSignal,
): Promise<{ snapshot: readonly S[]; live: O[] }> {
  // Disposal ends the iteration, so an abort cannot leave the loop waiting for a batch.
  const release = () => void subscription.dispose().catch(() => undefined);
  signal.addEventListener('abort', release, { once: true });
  try {
    signal.throwIfAborted();
    const snapshot = await subscription.snapshot;
    const live: O[] = [];
    let remaining = count;
    for await (const batch of subscription) {
      live.push(...batch.observations);
      if (--remaining === 0) break;
    }
    signal.throwIfAborted();
    if (remaining) throw new Error('The subscription ended before enough batches arrived.');
    return { snapshot, live };
  } finally {
    signal.removeEventListener('abort', release);
    await subscription.dispose();
  }
}

async function waitForParent(client: CommunicationClient, reference: string, signal: AbortSignal) {
  for (;;) {
    try {
      return await client.history.parent(reference, { signal });
    } catch (error) {
      const pending = error instanceof MoavApiError && ['PARENT_PENDING', 'PARENT_UNKNOWN'].includes(error.code ?? '');
      if (!pending) throw error;
    }
    await new Promise((resolve) => globalThis.setTimeout(resolve, 100));
    signal.throwIfAborted();
  }
}

/** Follows cursors to the end. A result too large for the page bound is an error, never a silent truncation. */
async function readHistory<T>(
  query: (cursor: string | undefined) => Promise<{
    readonly items: readonly { readonly items: readonly { readonly observation: T }[] }[];
    readonly hasMore: boolean;
    readonly nextCursor?: string | null;
  }>,
): Promise<T[]> {
  const observations: T[] = [];
  let cursor: string | undefined;
  for (let page = 0; page < MAX_PAGES; page++) {
    const result = await query(cursor);
    for (const series of result.items) observations.push(...series.items.map((item) => item.observation));
    if (!result.hasMore) return observations;
    if (!result.nextCursor) throw new Error('History has more pages but no cursor.');
    cursor = result.nextCursor;
  }
  throw new Error('History is larger than this example reads; narrow the window.');
}
