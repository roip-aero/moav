import { Reader, streamIdentity } from './validate.js';
import type {
  HistoryAvailability,
  HistoryPosition,
  HistoryOccurrence,
  HistoryParent,
  ReportKey,
  StreamKey,
  RecoveryQuery,
  RecoveryResult,
  SignalHistoryPage,
  ReportHistoryPage,
  SignalHistoryQuery,
  ReportHistoryQuery,
} from './types.js';
import type { ObservationInspector } from './subscription.js';

const r = new Reader('history');
type Obj = Record<string, unknown>;
function check(ok: unknown, p: string): asserts ok {
  if (!ok) r.fail(p, 'inconsistent history response');
}
export function identity(key: StreamKey | ReportKey) {
  return 'signalId' in key ? streamIdentity(key) : JSON.stringify([key.providerId, key.entityId, key.reportId]);
}
export function same(a: HistoryPosition, b: HistoryPosition) {
  return a.lineage === b.lineage && a.token === b.token;
}
function position(value: unknown, lineage?: string) {
  const o = r.object(value, 'position');
  const l = r.string(o, 'lineage', 'position');
  check(l.trim() && (!lineage || lineage === l) && r.string(o, 'token', 'position').trim(), 'position');
  return value as HistoryPosition;
}
function utc(o: Obj, k: string) {
  r.timestamp(o, k, '$');
  const t = r.string(o, k, '$');
  check(/(Z|\+00:00)$/.test(t), k);
  return (
    t.slice(0, 19) +
    t
      .slice(19)
      .replace(/Z|\+00:00|\./g, '')
      .padEnd(7, '0')
  );
}
function range(v: unknown) {
  const o = r.object(v, 'range');
  check(utc(o, 'from') < utc(o, 'to'), 'range');
}
function count(o: Obj, k: string) {
  const n = o[k];
  check(typeof n === 'number' && Number.isSafeInteger(n) && n >= 0, k);
  return n;
}
export function availability(value: unknown) {
  const o = r.object(value, 'metadata');
  position(o['committedPosition']);
  r.boolean(o, 'degraded', '$');
  r.optionalNumber(o, 'recordingLagMs', '$');
  check('recordingLagMs' in o && Number(String(o['recordingLagMs'])) >= 0, 'recordingLagMs');
  if ('available' in o) range(o['available']);
  const c = r.object(o['receiptCoverage'], 'receiptCoverage');
  range(c['requested']);
  r.oneOf(c, 'status', ['complete', 'partial', 'unknown'], 'coverage');
  r.list(c, 'covered', '$', range);
  r.list(c, 'gaps', '$', (v, p) => {
    const g = r.object(v, p);
    check(c['status'] !== 'complete', p);
    range(g['interval']);
    r.boolean(g, 'uncertain', p);
    r.string(g, 'reason', p);
    r.optionalString(g, 'providerId', p);
    if ('lostCount' in g) r.int64(g, 'lostCount', p);
  });
  return value as HistoryAvailability;
}
function occurrence(value: unknown, inspect: ObservationInspector, lineage?: string) {
  const o = r.object(value, 'item');
  position(o['position'], lineage);
  r.reportObservation(o['report'], 'report');
  const report = r.object(o['report'], 'report');
  const ids = new Set<string>();
  r.list(o, 'signals', '$', (v, p) => {
    r.observation(v, p);
    const s = r.object(v, p);
    for (const k of [
      'providerId',
      'entityId',
      'reportId',
      'catalogRevision',
      'gatewaySessionId',
      'observationRef',
      'ingestionSequence',
      'receivedTimestamp',
    ])
      check(s[k] === report[k], p + '.' + k);
    const id = r.string(s, 'signalId', p);
    check(!ids.has(id), p);
    ids.add(id);
    inspect(v as StreamKey & HistoryOccurrence['signals'][number], 'history', p);
  });
  return value as HistoryOccurrence;
}
export function parent(v: unknown, ref: string, inspect: ObservationInspector) {
  const o = r.object(v, 'parent');
  const { report } = occurrence(o['item'], inspect);
  const d = r.object(o['definition'], 'definition');
  r.report(d, 'definition');
  const s = r.object(o['schema'], 'schema');
  check(
    report.observationRef === ref &&
      d['id'] === report.reportId &&
      d['providerId'] === report.providerId &&
      d['schemaVersion'] === report.schemaVersion &&
      s['schemaId'] === d['schemaId'] &&
      s['version'] === report.schemaVersion &&
      'schema' in s,
    'parent',
  );
  return v as HistoryParent;
}
export function recovery(v: unknown, q: RecoveryQuery, inspect: ObservationInspector) {
  const o = r.object(v, 'recovery');
  const through = position(o['through'], q.after.lineage);
  check(!q.through || same(through, q.through), 'through');
  r.boolean(o, 'hasMore', '$');
  const tokens = new Set([q.after.token]);
  const refs = new Set<string>();
  let last = q.after;
  r.list(o, 'items', '$', (item, p) => {
    const a = occurrence(item, inspect, through.lineage);
    check(!tokens.has(a.position.token) && !refs.has(a.report.observationRef), p);
    check(!same(last, through), p);
    last = a.position;
    tokens.add(a.position.token);
    refs.add(a.report.observationRef);
  });
  check(refs.size <= (q.limit ?? 10000) && (!o['hasMore'] || (refs.size > 0 && !tokens.has(through.token))), 'items');
  check(o['hasMore'] || same(last, through), 'through');
  return v as RecoveryResult;
}
export function page(
  v: unknown,
  q: SignalHistoryQuery | ReportHistoryQuery,
  reports: boolean,
  inspect: ObservationInspector,
) {
  const o = r.object(v, 'page');
  const { committedPosition } = availability(o['metadata']);
  count(o, 'missingSourceCount');
  r.boolean(o, 'hasMore', '$');
  check(o['hasMore'] === 'nextCursor' in o, 'hasMore');
  if (o['hasMore']) check(r.string(o, 'nextCursor', '$').trim() && o['nextCursor'] !== q.cursor, 'nextCursor');
  const streams = new Set(q.streams.map(identity));
  let size = 0;
  r.list(o, 'items', '$', (series, p) => {
    const s = r.object(series, p);
    if (reports) r.reportKey(s['stream'], p);
    else r.streamKey(s['stream'], p);
    const key = identity(s['stream'] as StreamKey | ReportKey);
    check(streams.delete(key), p);
    function item(value: unknown) {
      const i = r.object(value, p);
      position(i['position'], committedPosition.lineage);
      utc(i, 'timestamp');
      r.boolean(i, 'usedReceiptFallback', p);
      const obs = i['observation'];
      if (reports) r.reportObservation(obs, p);
      else {
        r.observation(obs, p);
        inspect(obs as HistoryOccurrence['signals'][number], 'history', p);
      }
      check(identity(obs as StreamKey | ReportKey) === key, p);
    }
    if ('previous' in s) {
      size++;
      item(s['previous']);
    }
    r.list(s, 'items', p, (a) => {
      check(q.mode !== 'numericBuckets', p);
      size++;
      item(a);
    });
    check('buckets' in s === (q.mode === 'numericBuckets'), p);
    r.optionalList(s, 'buckets', p, (b, path) => {
      size++;
      const bucket = r.object(b, path);
      range(b);
      const total = count(bucket, 'totalCount'),
        valid = count(bucket, 'validCount');
      check(valid <= total, path);
      const quality = r.object(bucket['qualityCounts'], path);
      for (const k of [
        'present',
        'absent',
        'null',
        'unknown',
        'valid',
        'invalid',
        'duplicate',
        'outOfOrder',
        'sourceTimeUnavailable',
        'outsideExpectedRange',
      ])
        check(count(quality, k) <= total, path);
      check(
        count(quality, 'present') + count(quality, 'absent') + count(quality, 'null') === total &&
          count(quality, 'valid') + count(quality, 'invalid') + count(quality, 'unknown') === total,
        path,
      );
      for (const k of ['first', 'last', 'minimum', 'maximum']) {
        check(k in bucket === valid > 0, path);
        if (valid) item(bucket[k]);
      }
      check('average' in bucket === valid > 0, path);
      if (valid) check(/^-?\d+(?:\.\d+)?(?:[Ee][+-]?\d+)?$/.test(r.string(bucket, 'average', path)), path);
    });
  });
  check(!streams.size && size <= Math.min(q.limit ?? 10000, 10000) && (!o['hasMore'] || size > 0), 'items');
  return v as SignalHistoryPage | ReportHistoryPage;
}
