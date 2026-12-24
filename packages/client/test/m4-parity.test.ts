// M4 cross-SDK parity. Without MOAV_M4_CONTROL this runs scripts/m4-parity.mjs, which starts the gateway host and the
// C# driver and then runs this file again as the TypeScript driver. Skip with MOAV_SKIP_INTEGRATION=1.
// The driver steps mirror tests/Moav.Client.Tests/M4ParityDriverTests.cs.
import { execFile } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, it } from 'vitest';
import { CommunicationClient, MoavApiError, MoavSubscriptionError } from '../src/index.js';
import type {
  DeliveryMode,
  HistoryPosition,
  RecoveryPolicy,
  RecoveryResult,
  ReportHistoryQuery,
  ReportSubscription,
  SignalHistoryQuery,
  SignalSubscription,
  StreamKey,
  SubscribeSignalsOptions,
} from '../src/index.js';
import { repoRoot } from './helpers/gateway.js';

const control = process.env['MOAV_M4_CONTROL'];
const LEVEL: StreamKey = { providerId: 'demo.uav-a', entityId: 'unit-a', signalId: 'a.level' };
const OTHER: StreamKey = { ...LEVEL, entityId: 'unit-a2' };
const REPORT = { providerId: 'demo.uav-a', entityId: 'unit-a', reportId: 'a.overview' };

it.skipIf(control || process.env['MOAV_SKIP_INTEGRATION'] === '1')(
  'both SDKs agree on the M4 parity scenarios',
  async () => {
    const output = await new Promise<string>((resolve, reject) => {
      execFile(
        process.execPath,
        [join(repoRoot, 'scripts', 'm4-parity.mjs')],
        { cwd: repoRoot, maxBuffer: 16 * 1024 * 1024, windowsHide: true },
        (error, stdout, stderr) => (error ? reject(new Error(`${stdout}\n${stderr}`)) : resolve(stdout)),
      );
    });
    expect(output).toContain('M4 parity passed');
  },
  600_000,
);

it.runIf(control)('TypeScript parity driver', { timeout: 180_000 }, async () => {
  const dataset = JSON.parse(readFileSync(process.env['MOAV_M4_DATASET'] as string, 'utf8')) as Dataset;
  const leaks: Record<string, unknown> = {};
  const result = {
    history: await history(dataset),
    delivery: {
      modes: await modes(leaks),
      replacement: await replacement(leaks),
      gap: await gap(leaks),
      reconnect: await reconnect(leaks),
      unusableCheckpoint: await unusableCheckpoint(leaks),
    },
    restart: await restart(leaks),
    leaks,
  };
  writeFileSync(process.env['MOAV_M4_OUT'] as string, JSON.stringify(result));
});

interface Dataset {
  readonly base: string;
  readonly window: { readonly from: number; readonly to: number };
  readonly availability: { readonly from: number; readonly to: number };
  readonly bucketWidthMs: number;
}
type Leaks = Record<string, unknown>;

// ---- Control API of the gateway host -----------------------------------------------------------------------------------

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

async function post(path: string, body: unknown = {}): Promise<Record<string, unknown>> {
  const response = await fetch(`${control}/${path}`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify(body),
    signal: AbortSignal.timeout(30_000),
  });
  if (!response.ok) throw new Error(`${path}: HTTP ${response.status}`);
  return (await response.json()) as Record<string, unknown>;
}

async function open(clock: string, history = false, queueCapacity?: number) {
  const opened = await post('open', { clock, history, queueCapacity });
  return { id: opened['id'] as string, url: opened['url'] as string };
}

const emit = (id: string, entity: string, ...levels: number[]) => post(`${id}/emit`, { entity, levels });
const advance = (id: string) => () => post(`${id}/advance`, { milliseconds: 100 });
const client = (url: string) => new CommunicationClient({ baseUrl: url, applicationId: 'm4-parity' });

async function until(condition: () => boolean, what: string, step?: () => Promise<unknown>) {
  const deadline = Date.now() + 20_000;
  while (!condition()) {
    if (Date.now() > deadline) throw new Error(`Timed out waiting for ${what}`);
    await step?.();
    await sleep(20);
  }
}

async function released(id: string, scenario: string, leaks: Leaks) {
  const deadline = Date.now() + 5_000;
  for (;;) {
    const { subscriptions, streams, loops } = await post(`${id}/stats`);
    leaks[scenario] = { subscriptions, streams, loops };
    if ((!subscriptions && !streams && !loops) || Date.now() > deadline) return;
    await sleep(20);
  }
}

// ---- History queries and export ----------------------------------------------------------------------------------------

async function history(dataset: Dataset) {
  const { id, url } = await open('dataset', true);
  const sdk = client(url);
  const at = (seconds: number) => new Date(Date.parse(dataset.base) + seconds * 1000).toISOString();
  const from = at(dataset.window.from);
  const to = at(dataset.window.to);
  const width = dataset.bucketWidthMs;
  const one = { providerId: 'test.one', entityId: 'a', signalId: 'test.number' };
  const two = { ...one, providerId: 'test.two' };
  const raw: SignalHistoryQuery = { streams: [one, two], from, to, includePrevious: true };
  async function collect<T>(pages: AsyncIterable<T>) {
    const all: T[] = [];
    for await (const page of pages) {
      all.push(page);
      if (all.length > 40) throw new Error('Pagination does not end.');
    }
    return all;
  }
  const signals = (query: SignalHistoryQuery) => collect(sdk.history.signalPages(query));
  const reports: ReportHistoryQuery = {
    streams: ['test.one', 'test.two'].map((providerId) => ({ providerId, entityId: 'a', reportId: 'test.packet' })),
    from,
    to,
    timeBasis: 'received',
    includePrevious: true,
    limit: 2,
  };
  const exported = async (format: 'csv' | 'zip', excludedFlags?: 'duplicate'[]) => {
    const parts: Uint8Array[] = [];
    const request = { format, streams: [one, two], from, to, ...(excludedFlags ? { excludedFlags } : {}) };
    for await (const part of sdk.history.export(request)) parts.push(part);
    return Buffer.concat(parts).toString('base64');
  };
  const result = {
    source: await signals(raw),
    sourcePaged: await signals({ ...raw, limit: 2 }),
    receivedPaged: await signals({ ...raw, timeBasis: 'received', limit: 1 }),
    effectivePaged: await signals({ ...raw, timeBasis: 'effective', limit: 3 }),
    excludeDuplicates: await signals({ ...raw, qualityPolicy: 'excludeDuplicates' }),
    validMeasurements: await signals({ ...raw, qualityPolicy: 'validMeasurements' }),
    requiredFlags: await signals({ ...raw, requiredFlags: ['outOfOrder'] }),
    excludedFlags: await signals({ ...raw, excludedFlags: ['duplicate', 'outsideExpectedRange'] }),
    reports: await collect(sdk.history.reportPages(reports)),
    buckets: await signals({ ...raw, mode: 'numericBuckets', bucketWidthMs: width, includePrevious: false }),
    validBuckets: await signals({
      ...raw,
      mode: 'numericBuckets',
      bucketWidthMs: width,
      includePrevious: false,
      qualityPolicy: 'validMeasurements',
    }),
    transitions: await signals({
      streams: [
        { ...one, signalId: 'test.flag' },
        { ...one, signalId: 'test.mode' },
      ],
      from,
      to,
      mode: 'stateTransitions',
    }),
    availability: await sdk.history.availability({
      from: at(dataset.availability.from),
      to: at(dataset.availability.to),
    }),
    parents: [await sdk.history.parent('m4-ref-01'), await sdk.history.parent('m4-ref-04')],
    csv: await exported('csv'),
    csvFiltered: await exported('csv', ['duplicate']),
    zip: await exported('zip'),
  };
  await sdk.dispose();
  await post(`${id}/close`);
  return result;
}

// ---- Live delivery -----------------------------------------------------------------------------------------------------

interface Observed {
  readonly value?: unknown;
  readonly data?: unknown;
  readonly ingestionSequence: string;
}
const level = (o: Observed) => (o.value ?? (o.data as { sampleLevel: number }).sampleLevel) as number;

/** Levels and ingestion sequences one handle delivered. */
function record(handle: SignalSubscription | ReportSubscription) {
  const items: Observed[] = [];
  (handle as SignalSubscription).onBatch((batch) => items.push(...(batch.observations as readonly Observed[])));
  return {
    handle,
    saw: (value: number) => items.some((o) => level(o) === value),
    levels: () => items.map(level),
    identities: () => items.map((o) => `${level(o)}@${o.ingestionSequence}`),
  };
}

async function latest(handle: SignalSubscription | ReportSubscription) {
  const states = (await handle.snapshot) as readonly { readonly latest?: Observed | null }[];
  const observation = states[0]?.latest;
  return observation ? level(observation) : null;
}

const options = (stream: StreamKey, delivery: DeliveryMode = 'everyObservation'): SubscribeSignalsOptions => ({
  streams: [stream],
  delivery,
  ...(delivery === 'latest' ? { intervalMs: 1000 } : {}),
});

async function modes(leaks: Leaks) {
  const { id, url } = await open('manual');
  const sdk = client(url);
  await sdk.connect();
  const handles: [string, ReturnType<typeof record>][] = [];
  for (const mode of ['everyObservation', 'onChange', 'latest'] as const) {
    handles.push([`signal.${mode}`, record(await sdk.subscribeSignals(options(LEVEL, mode)))]);
    const report = { ...options(LEVEL, mode), streams: [REPORT] };
    handles.push([`report.${mode}`, record(await sdk.subscribeReports(report))]);
  }
  await emit(id, 'unit-a', 5, 5, 7, 7, 9);
  await until(() => handles.every(([, h]) => h.saw(9)), 'the first window', advance(id));
  await emit(id, 'unit-a', 100);
  await until(() => handles.every(([, h]) => h.saw(100)), 'the second window', advance(id));
  const result = Object.fromEntries(handles.map(([name, h]) => [name, h.identities()]));
  for (const [, h] of handles) await h.handle.dispose();
  await released(id, 'modes', leaks);
  await sdk.dispose();
  await post(`${id}/close`);
  return result;
}

async function replacement(leaks: Leaks) {
  const { id, url } = await open('manual');
  const sdk = client(url);
  await sdk.connect();
  const handle = await sdk.subscribeSignals(options(LEVEL));
  const delivered = record(handle);
  await emit(id, 'unit-a', 1);
  await emit(id, 'unit-a2', 2);
  await until(() => delivered.saw(1), 'the first selection', advance(id));

  await handle.update(options(OTHER));
  const replacementSnapshot = await latest(handle);
  await emit(id, 'unit-a', 3);
  await emit(id, 'unit-a2', 4);
  await until(() => delivered.saw(4), 'the replacement', advance(id));

  const rejected = await handle.update(options({ ...OTHER, signalId: 'a.unknown' })).catch((e: unknown) => e);
  expect(rejected).toBeInstanceOf(MoavSubscriptionError);
  await emit(id, 'unit-a2', 5);
  await until(() => delivered.saw(5), 'delivery after the rejected update', advance(id));

  const result = {
    delivered: delivered.identities(),
    replacementSnapshot,
    rejection: (rejected as MoavSubscriptionError).code,
    revision: handle.ack.revision,
  };
  await handle.dispose();
  await released(id, 'replacement', leaks);
  await sdk.dispose();
  await post(`${id}/close`);
  return result;
}

async function gap(leaks: Leaks) {
  const { id, url } = await open('manual', false, 4);
  const sdk = client(url);
  await sdk.connect();
  const handle = await sdk.subscribeSignals(options(LEVEL));
  const delivered = record(handle);
  await emit(id, 'unit-a', 1, 2, 3, 4, 5, 6);
  await until(() => handle.state === 'faulted', 'the delivery gap', advance(id));
  const reported = handle.deliveryGaps[0];
  if (!reported) throw new Error('no gap');
  await released(id, 'gap', leaks);
  const again = await sdk.subscribeSignals(options(LEVEL));
  const result = {
    state: handle.state,
    lost: reported.lost,
    reason: reported.reason,
    closed: reported.closed,
    delivered: delivered.identities(),
    resubscribedSnapshot: await latest(again),
  };
  await again.dispose();
  await released(id, 'gapResubscribe', leaks);
  await sdk.dispose();
  await post(`${id}/close`);
  return result;
}

const backfill = (after?: HistoryPosition): RecoveryPolicy => ({
  mode: 'historicalBackfill',
  durationMs: 30_000,
  ...(after ? { after } : {}),
});
const recovering = (recovery: RecoveryPolicy) => ({ ...options(LEVEL), recovery });
const restored = (handle: SignalSubscription | ReportSubscription) => handle.recoveries > 0 && handle.state === 'live';

async function reconnect(leaks: Leaks) {
  const { id, url } = await open('real', true);
  const sdk = client(url);
  await sdk.connect();
  const snapshot = record(await sdk.subscribeSignals(recovering('snapshot')));
  const liveOnly = record(await sdk.subscribeSignals(recovering('liveOnly')));
  const historical = record(await sdk.subscribeSignals(recovering(backfill())));
  const reports = record(await sdk.subscribeReports({ streams: [REPORT], recovery: backfill() }));
  const all = [snapshot, liveOnly, historical, reports];
  await emit(id, 'unit-a', 1, 2);
  await until(() => all.every((h) => h.saw(2)), 'delivery before the outage');

  await post(`${id}/disconnect`);
  await emit(id, 'unit-a', 3, 4);
  await post(`${id}/reconnect`);
  await until(() => all.every((h) => restored(h.handle)), 'restoration');
  await emit(id, 'unit-a', 5);
  await until(() => all.every((h) => h.saw(5)), 'delivery after the outage');

  const result = {
    snapshot: { delivered: snapshot.levels(), snapshot: await latest(snapshot.handle) },
    liveOnly: { delivered: liveOnly.levels() },
    historicalBackfill: {
      delivered: historical.levels(),
      snapshot: await latest(historical.handle),
      complete: historical.handle.recoveryError === undefined,
    },
    reportBackfill: {
      delivered: reports.levels(),
      snapshot: await latest(reports.handle),
      complete: reports.handle.recoveryError === undefined,
    },
  };
  for (const h of all) await h.handle.dispose();
  await released(id, 'reconnect', leaks);
  await sdk.dispose();
  await post(`${id}/close`);
  return result;
}

async function unusableCheckpoint(leaks: Leaks) {
  const { id, url } = await open('real', true);
  const sdk = client(url);
  const before = (await sdk.history.availability()).committedPosition;
  await emit(id, 'unit-a', 1);
  await post(`${id}/retain`);
  await sdk.connect();
  const expired = record(await sdk.subscribeSignals(recovering(backfill(before))));
  const foreign = record(await sdk.subscribeSignals(recovering(backfill({ ...before, lineage: 'm4-other-lineage' }))));
  const all = [expired, foreign];
  await emit(id, 'unit-a', 2);
  await until(() => all.every((h) => h.saw(2)), 'delivery before the outage');
  await post(`${id}/disconnect`);
  await emit(id, 'unit-a', 3);
  await post(`${id}/reconnect`);
  await until(() => all.every((h) => restored(h.handle)), 'restoration');

  const outcome = async (h: typeof expired) => {
    const error = h.handle.recoveryError;
    return {
      delivered: h.levels(),
      snapshot: await latest(h.handle),
      complete: error === undefined,
      // SDK-specific wording: the runner asserts it per SDK instead of comparing it.
      diagnostic: error instanceof MoavApiError ? error.code : error?.message,
    };
  };
  const result = { expired: await outcome(expired), foreign: await outcome(foreign) };
  for (const h of all) await h.handle.dispose();
  await released(id, 'unusableCheckpoint', leaks);
  await sdk.dispose();
  await post(`${id}/close`);
  return result;
}

// ---- Restart, lineage reset and expiry over REST ------------------------------------------------------------------------

const occurrences = (page: RecoveryResult) =>
  page.items.map(
    (i) => `${(i.report.data as { sampleLevel: number }).sampleLevel}:${i.report.catalogRevision}:${i.signals.length}`,
  );

async function code(call: Promise<unknown>) {
  const error = await call.catch((e: unknown) => e);
  expect(error).toBeInstanceOf(MoavApiError);
  return (error as MoavApiError).code;
}

async function current(sdk: CommunicationClient) {
  const value = (await sdk.queryCurrentSignals([LEVEL])).items[0]?.latest?.value;
  return value ?? null;
}

async function restart(leaks: Leaks) {
  const opened = await open('real', true);
  const { id } = opened;
  const now = () => new Date().toISOString();
  let sdk = client(opened.url);
  const before = (await sdk.history.availability()).committedPosition;
  await sleep(20);
  const start = now();
  await emit(id, 'unit-a', 1);
  const processed = await sdk.history.recovery({ after: before });
  const checkpoint = processed.items.at(-1)?.position;
  if (!checkpoint) throw new Error('nothing processed');
  await emit(id, 'unit-a', 2, 3);
  await sdk.dispose();

  sdk = client((await post(`${id}/restart`, { revision: 'demo-a-r2' }))['url'] as string);
  await emit(id, 'unit-a', 4);
  const first = await sdk.history.recovery({ after: checkpoint, limit: 1 });
  await emit(id, 'unit-a', 5);
  const head = first.items[0];
  if (!head) throw new Error('nothing recovered');
  const rest = await sdk.history.recovery({ after: head.position, through: first.through });
  const parent = await sdk.history.parent(head.report.observationRef);
  const coverageAcrossRestart = (await sdk.history.availability({ from: start, to: now() })).receiptCoverage.status;
  await sdk.dispose();

  sdk = client((await post(`${id}/restart`, { freshDatabase: true }))['url'] as string);
  const newLineage = await code(sdk.history.recovery({ after: checkpoint }));
  const newLineageCurrent = await current(sdk);
  await emit(id, 'unit-a', 6);
  await sdk.connect();
  const handle = await sdk.subscribeSignals(options(LEVEL));
  const newLineageSnapshot = await latest(handle);
  await handle.dispose();
  await released(id, 'newLineage', leaks);

  const later = (await sdk.history.availability()).committedPosition;
  await sleep(20);
  const from = now();
  await emit(id, 'unit-a', 7);
  await post(`${id}/retain`);
  const result = {
    processed: occurrences(processed),
    first: occurrences(first),
    rest: occurrences(rest),
    more: [first.hasMore, rest.hasMore],
    parent: `${parent.item.report.catalogRevision}:${parent.schema.schemaId}:${parent.schema.version}`,
    coverageAcrossRestart,
    newLineage,
    newLineageCurrent,
    newLineageSnapshot,
    expired: await code(sdk.history.recovery({ after: later })),
    expiredCurrent: await current(sdk),
    expiredCoverage: (await sdk.history.availability({ from, to: now() })).receiptCoverage.status,
  };
  await sdk.dispose();
  await post(`${id}/close`);
  return result;
}
