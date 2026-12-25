// Pure rules of the historical investigation: form → query, pages → rows, coverage → warnings, errors → states.
import { MoavApiError, MoavConnectionError, isLosslessNumber, streamKeyToString } from '@moav/client';
import type {
  CatalogManifest,
  ExportRequest,
  HistoryAvailability,
  NumericBucket,
  SignalDescriptor,
  SignalHistoryPage,
  SignalHistoryQuery,
  SignalObservation,
  StreamKey,
} from '@moav/client';
import { isNumericSignal, requiresEntity, signalLabel } from '../../catalog';
import { describeError } from '../../format';

/** Rows asked for per page of raw observations. */
export const PAGE_SIZE = 200;
/** Rows the view holds at most; beyond that the user narrows the interval or exports. */
export const MAX_ROWS = 2000;
export const BUCKET_COUNTS: readonly number[] = [30, 60, 120];

export type QueryMode = 'raw' | 'numericBuckets' | 'stateTransitions';
export type TimeChoice = 'source' | 'received';
export type QualityChoice = 'allObservations' | 'excludeDuplicates' | 'validMeasurements';
export type Flag = SignalObservation['flags'][number];
export type FilterFlag = 'duplicate' | 'outOfOrder' | 'sourceTimeUnavailable';
export type FlagFilter = 'any' | 'only' | 'hide';
export type FlagFilters = Readonly<Record<FilterFlag, FlagFilter>>;

export const FLAG_LABELS: Readonly<Record<Flag, string>> = {
  duplicate: 'Duplicate',
  outOfOrder: 'Late (out of order)',
  sourceTimeUnavailable: 'No source time',
  outsideExpectedRange: 'Outside expected range',
};
export const FILTER_FLAGS: readonly FilterFlag[] = ['duplicate', 'outOfOrder', 'sourceTimeUnavailable'];
export const NO_FLAG_FILTERS: FlagFilters = { duplicate: 'any', outOfOrder: 'any', sourceTimeUnavailable: 'any' };

export interface Criteria {
  readonly streams: readonly StreamKey[];
  readonly from: string;
  readonly to: string;
  readonly timeBasis: TimeChoice;
  readonly qualityPolicy: QualityChoice;
  readonly flags: FlagFilters;
}

export interface QueryCriteria extends Criteria {
  readonly mode: QueryMode;
  readonly bucketCount: number;
}

const UTC = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,7})?)?(Z|\+00:00)$/;

/** Why `[from, to)` cannot be queried, or `null`. */
export function intervalProblem(from: string, to: string): string | null {
  const valid = (text: string): boolean => UTC.test(text) && !Number.isNaN(Date.parse(text));
  if (!valid(from) || !valid(to)) {
    return 'Enter From and To as UTC times, for example 2026-01-31T09:30:00Z.';
  }
  return Date.parse(from) < Date.parse(to) ? null : 'From must be before To.';
}

export interface StreamOption {
  readonly title: string;
  readonly value: string;
  readonly key: StreamKey;
  readonly signal: SignalDescriptor;
}

/** Every signal stream of the catalog: one per entity for entity-scoped signals. */
export function streamOptions(catalog: CatalogManifest): StreamOption[] {
  return catalog.signals.flatMap((signal) => {
    const source = catalog.sources.find((s) => s.providerId === signal.providerId)?.displayName || signal.providerId;
    const option = (key: StreamKey, entity?: string): StreamOption => ({
      title: [source, entity, signalLabel(signal)].filter(Boolean).join(' · '),
      value: streamKeyToString(key),
      key,
      signal,
    });
    const base = { providerId: signal.providerId, signalId: signal.id };
    if (!requiresEntity(catalog, signal)) {
      return [option(base)];
    }
    return catalog.entities
      .filter((e) => e.providerId === signal.providerId)
      .map((e) => option({ ...base, entityId: e.id }, e.displayName || e.id));
  });
}

/** Why the selected streams cannot be queried in `mode`, or `null`. */
export function modeProblem(selected: readonly StreamOption[], mode: QueryMode): string | null {
  if (mode === 'numericBuckets' && !selected.every((o) => isNumericSignal(o.signal))) {
    return 'Buckets need numeric streams only. Remove the other streams or choose another mode.';
  }
  if (mode === 'stateTransitions' && !selected.every((o) => ['boolean', 'enum'].includes(o.signal.valueType))) {
    return 'State transitions need boolean or enum streams only. Remove the other streams or choose another mode.';
  }
  return null;
}

/** CSV holds scalar values only. */
export function csvAllowed(selected: readonly StreamOption[]): boolean {
  return selected.every((o) => o.signal.valueType !== 'array' && o.signal.valueType !== 'object');
}

function flagQuery(flags: FlagFilters): Pick<SignalHistoryQuery, 'requiredFlags' | 'excludedFlags'> {
  const required = FILTER_FLAGS.filter((f) => flags[f] === 'only');
  const excluded = FILTER_FLAGS.filter((f) => flags[f] === 'hide');
  return {
    ...(required.length ? { requiredFlags: required } : {}),
    ...(excluded.length ? { excludedFlags: excluded } : {}),
  };
}

function selection(criteria: Criteria) {
  return {
    streams: criteria.streams,
    from: criteria.from,
    to: criteria.to,
    timeBasis: criteria.timeBasis,
    qualityPolicy: criteria.qualityPolicy,
    ...flagQuery(criteria.flags),
  };
}

export function buildQuery(criteria: QueryCriteria): SignalHistoryQuery {
  const base = { ...selection(criteria), mode: criteria.mode };
  switch (criteria.mode) {
    case 'raw':
      return { ...base, limit: PAGE_SIZE };
    case 'stateTransitions':
      return { ...base, includePrevious: true, limit: MAX_ROWS };
    case 'numericBuckets': {
      const duration = Date.parse(criteria.to) - Date.parse(criteria.from);
      return { ...base, bucketWidthMs: Math.max(1, Math.ceil(duration / criteria.bucketCount)), limit: 10_000 };
    }
  }
}

export function buildExportRequest(criteria: Criteria, format: ExportRequest['format']): ExportRequest {
  return { format, ...selection(criteria) };
}

export interface Row {
  readonly key: string;
  readonly stream: string;
  readonly observation: SignalObservation;
  /** The time on the selected basis. */
  readonly timestamp: string;
  readonly usedReceiptFallback: boolean;
}

export interface TransitionRow extends Row {
  /** `undefined` for the first known state. */
  readonly previous: SignalObservation | undefined;
}

type Item = SignalHistoryPage['items'][number]['items'][number];

function row(stream: string, item: Item): Row {
  return {
    key: `${stream}/${item.position.token}/${item.observation.observationRef}`,
    stream,
    observation: item.observation,
    timestamp: item.timestamp,
    usedReceiptFallback: item.usedReceiptFallback,
  };
}

/** Oldest first; equal milliseconds are ordered by the exact text. */
export function byTime(a: Row, b: Row): number {
  return Date.parse(a.timestamp) - Date.parse(b.timestamp) || a.timestamp.localeCompare(b.timestamp);
}

export function rawRows(page: SignalHistoryPage): Row[] {
  return page.items
    .flatMap((series) => series.items.map((item) => row(streamKeyToString(series.stream), item)))
    .sort(byTime);
}

export function transitionRows(page: SignalHistoryPage): TransitionRow[] {
  return page.items
    .flatMap((series) =>
      series.items.map((item, i) => ({
        ...row(streamKeyToString(series.stream), item),
        previous: i > 0 ? series.items[i - 1]?.observation : series.previous?.observation,
      })),
    )
    .sort(byTime);
}

export function pageIsEmpty(page: SignalHistoryPage): boolean {
  return page.items.every((s) => s.items.length === 0 && (s.buckets ?? []).every((b) => b.totalCount === 0));
}

/** JSON text that keeps numbers the SDK could not hold in a `number` exactly as received. */
export function exactJson(value: unknown, indent = ''): string {
  if (isLosslessNumber(value)) {
    return value.value;
  }
  if (value === null || typeof value !== 'object') {
    return JSON.stringify(value) ?? 'null';
  }
  const inner = `${indent}  `;
  const list = Array.isArray(value);
  const parts = list
    ? value.map((v) => exactJson(v, inner))
    : Object.entries(value).map(([k, v]) => `${JSON.stringify(k)}: ${exactJson(v, inner)}`);
  const [open, close] = list ? ['[', ']'] : ['{', '}'];
  return parts.length ? `${open}\n${inner}${parts.join(`,\n${inner}`)}\n${indent}${close}` : `${open}${close}`;
}

/** An observation's value as text, keeping explicit `null` apart from a missing value. */
export function valueText(observation: SignalObservation, unit?: string): string {
  if (observation.availability === 'absent') {
    return '(absent)';
  }
  if (observation.availability === 'null') {
    return 'null';
  }
  const value = observation.value;
  const text = typeof value === 'string' ? value : exactJson(value);
  return unit ? `${text} ${unit}` : text;
}

export interface Warning {
  readonly id: 'partial' | 'unknown' | 'gap' | 'expired' | 'degraded' | 'missingSource';
  readonly title: string;
  readonly text: string;
}

const RETENTION_REASONS: readonly string[] = ['retention', 'diskPressure'];

type Gap = HistoryAvailability['receiptCoverage']['gaps'][number];

function gapText(gap: Gap): string {
  const lost = gap.lostCount === undefined ? '' : `, ${gap.lostCount} lost`;
  const source = gap.providerId === undefined ? '' : `, source ${gap.providerId}`;
  return `${gap.interval.from} to ${gap.interval.to} (${gap.reason}${source}${lost}${gap.uncertain ? ', uncertain' : ''})`;
}

function gapList(gaps: readonly Gap[]): string {
  const shown = gaps.slice(0, 5).map(gapText).join('; ');
  return gaps.length > 5 ? `${shown}; and ${gaps.length - 5} more` : shown;
}

/** What limits the completeness of a result (history.md "Coverage"). Coverage is measured on receipt time. */
export function coverageWarnings(metadata: HistoryAvailability, missingSourceCount: number): Warning[] {
  const { status, gaps } = metadata.receiptCoverage;
  const expired = gaps.filter((g) => RETENTION_REASONS.includes(g.reason));
  const lost = gaps.filter((g) => !RETENTION_REASONS.includes(g.reason));
  const warnings: Warning[] = [];
  if (status === 'partial') {
    warnings.push({ id: 'partial', title: 'Partial coverage', text: 'Parts of this interval are not recorded.' });
  } else if (status === 'unknown') {
    warnings.push({
      id: 'unknown',
      title: 'Coverage unknown',
      text: 'The recorder cannot confirm that this interval is complete, for example because it has not reached the end of it or was not running.',
    });
  }
  if (lost.length) {
    warnings.push({ id: 'gap', title: 'Recording gap', text: gapList(lost) });
  }
  if (expired.length) {
    warnings.push({
      id: 'expired',
      title: 'Removed by retention',
      text: `Older observations were deleted and cannot be queried: ${gapList(expired)}`,
    });
  }
  if (metadata.degraded) {
    warnings.push({ id: 'degraded', title: 'Recorder degraded', text: 'Recent observations may be missing.' });
  }
  if (missingSourceCount > 0) {
    warnings.push({
      id: 'missingSource',
      title: 'Observations without source time',
      text: `${missingSourceCount} observations have no source time and are not placed on the source time basis. Choose the receipt time basis to see them.`,
    });
  }
  return warnings;
}

export type FailureKind = 'disabled' | 'unavailable' | 'limit' | 'cursor' | 'parent' | 'invalid' | 'error';

export interface Failure {
  readonly kind: FailureKind;
  readonly title: string;
  /** What happened and what the user can do next. */
  readonly message: string;
  readonly action: string;
}

function failureOf(kind: FailureKind, title: string, message: string, action = 'Retry'): Failure {
  return { kind, title, message, action };
}

export function classifyFailure(error: unknown): Failure {
  const detail = describeError(error);
  if (error instanceof MoavConnectionError) {
    return failureOf('unavailable', 'Gateway unreachable', `${detail}. Check the connection, then retry.`);
  }
  if (!(error instanceof MoavApiError)) {
    return failureOf('error', 'Request failed', detail);
  }
  switch (error.code) {
    case 'HISTORY_DISABLED':
      return failureOf(
        'disabled',
        'History is disabled',
        'This gateway does not record. Enable History:Enabled on the gateway, restart it, then check again.',
        'Check again',
      );
    case 'HISTORY_UNAVAILABLE':
      return failureOf(
        'unavailable',
        'History is unavailable',
        `The recorder cannot be read now. Retry shortly; if it persists, check the gateway log. ${detail}`,
      );
    case 'HISTORY_QUERY_LIMIT':
    case 'HISTORY_EXPORT_LIMIT':
      return failureOf('limit', 'Gateway is busy', `Wait a moment, then retry. ${detail}`);
    case 'CURSOR_INVALID':
    case 'CURSOR_EXPIRED':
    case 'CURSOR_FOREIGN':
    case 'CURSOR_RETENTION':
      return failureOf(
        'cursor',
        'This result can no longer be continued',
        `Run the query again. ${detail}`,
        'Run again',
      );
    case 'PARENT_PENDING':
      return failureOf('parent', 'Parent report not recorded yet', 'Retry in a moment.');
    case 'PARENT_EXPIRED':
      return failureOf('parent', 'Parent report expired', 'Retention removed it. Choose a newer observation.');
    case 'PARENT_UNKNOWN':
      return failureOf('parent', 'Parent report unknown', 'The gateway has no record of it. Run the query again.');
    default:
      break;
  }
  const fields = error.errors;
  if (error.status === 429 || (typeof fields === 'object' && fields !== null && 'limit' in fields)) {
    return failureOf(
      'limit',
      'Query limit reached',
      `Narrow the interval, or choose fewer streams or buckets, then retry. ${detail}`,
    );
  }
  return error.status === 400
    ? failureOf('invalid', 'The gateway rejected the query', `Change the selection, then retry. ${detail}`)
    : failureOf('error', 'Request failed', detail);
}

export interface Plot {
  readonly index: number;
  readonly x: number;
  readonly width: number;
  /** `null` for an empty bucket. */
  readonly y: { readonly min: number; readonly max: number; readonly average: number } | null;
}

export interface Domain {
  readonly min: number;
  readonly max: number;
}

export function bucketNumber(item: NumericBucket['minimum']): number {
  return Number(item ? valueText(item.observation) : Number.NaN);
}

/** Common value range, so series of one unit share a scale. */
export function bucketDomain(buckets: readonly NumericBucket[]): Domain {
  let min = Number.POSITIVE_INFINITY;
  let max = Number.NEGATIVE_INFINITY;
  for (const b of buckets) {
    if (b.validCount) {
      min = Math.min(min, bucketNumber(b.minimum));
      max = Math.max(max, bucketNumber(b.maximum));
    }
  }
  if (!Number.isFinite(min) || !Number.isFinite(max)) {
    return { min: 0, max: 1 };
  }
  return min === max ? { min: min - 1, max: max + 1 } : { min, max };
}

/** Positions in a `width` × `height` box, y growing downwards. */
export function plotBuckets(buckets: readonly NumericBucket[], domain: Domain, width: number, height: number): Plot[] {
  const step = width / Math.max(1, buckets.length);
  const y = (v: number): number => height - ((v - domain.min) / (domain.max - domain.min)) * height;
  return buckets.map((b, index) => ({
    index,
    x: index * step,
    width: step,
    y: b.validCount
      ? { min: y(bucketNumber(b.minimum)), max: y(bucketNumber(b.maximum)), average: y(Number(b.average)) }
      : null,
  }));
}

/** Runs of consecutive non-empty buckets; lines are never drawn across an empty one. */
export function segments(plots: readonly Plot[]): Plot[][] {
  const runs: Plot[][] = [];
  let run: Plot[] | undefined;
  for (const plot of plots) {
    if (!plot.y) {
      run = undefined;
      continue;
    }
    if (!run) {
      runs.push((run = []));
    }
    run.push(plot);
  }
  return runs;
}
