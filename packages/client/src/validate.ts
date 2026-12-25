// Runtime validation of the M1 wire contract (sdk.md: "Validate envelopes and representations by default").
// Validators check required fields, types, int64 decimal strings, UTC timestamps, known enum strings and the
// availability/value rule, then return the input typed. Unknown extra properties are tolerated (forward compatible).
import { MoavProtocolError } from './errors.js';
import { isLosslessNumber, hasNonIntegerToken } from './json.js';
import type {
  CatalogManifest,
  CurrentReportsResult,
  CurrentSignalState,
  CurrentSignalsResult,
  SchemaDescriptor,
  DeliveryGap,
  EntityDescriptor,
  HealthChanged,
  ProviderStatus,
  SystemDiagnostics,
  SystemHealth,
  Page,
  ReportDescriptor,
  SignalBatch,
  SignalDescriptor,
  SignalObservation,
  SnapshotChunk,
  SnapshotComplete,
  StreamKey,
  SubscriptionAck,
  SystemInfo,
} from './types.js';

/** Read only routing fields until the event is known to belong to this handle. */
export function eventIdentity(value: unknown, kind: string) {
  const r = new Reader(kind);
  const o = r.object(value, ROOT);
  const revision = kind === 'SubscriptionAck' ? 'revision' : 'subscriptionRevision';
  r.string(o, 'gatewaySessionId', ROOT);
  r.int64(o, 'generation', ROOT);
  r.integer(o, revision, ROOT);
  return {
    gatewaySessionId: o['gatewaySessionId'] as string,
    generation: o['generation'] as string,
    subscriptionRevision: o[revision] as number,
  };
}

/** Canonical decimal integer: no leading zeros, no "-0", at most 19 digits (range checked separately). */
const INT64 = /^(?:0|-?[1-9]\d{0,18})$/;
const INT64_MAX = '9223372036854775807';
const INT64_MIN_MAGNITUDE = '9223372036854775808';
/** The gateway's UtcTimestamp shape: YYYY-MM-DDTHH:MM:SS[.f{1,7}](Z|±HH:MM). Field ranges are checked separately. */
const TIMESTAMP = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.\d{1,7})?(?:Z|[+-](\d{2}):(\d{2}))$/;

/** True for a canonical signed 64-bit decimal string. Compared as text; never converted to a number. */
export function isInt64String(value: string): boolean {
  if (!INT64.test(value)) {
    return false;
  }
  const negative = value.startsWith('-');
  const digits = negative ? value.slice(1) : value;
  // Equal-length decimal strings without leading zeros compare like the numbers they denote.
  return digits.length < 19 || digits <= (negative ? INT64_MIN_MAGNITUDE : INT64_MAX);
}

/**
 * True for a wire timestamp that is a real calendar date and time: year 0001-9999, month 01-12, a valid day for the
 * month (leap years included), hour 00-23, minute and second 00-59, 1-7 fractional digits, and `Z` or an offset within
 * ±14:00. The string is checked only; it is never converted to `Date`.
 */
export function isWireTimestamp(value: string): boolean {
  const match = TIMESTAMP.exec(value);
  if (!match) {
    return false;
  }
  const [, y, mo, d, h, mi, se, oh, om] = match;
  const year = Number(y);
  const month = Number(mo);
  const day = Number(d);
  if (year < 1 || month < 1 || month > 12 || day < 1 || day > daysInMonth(year, month)) {
    return false;
  }
  if (Number(h) > 23 || Number(mi) > 59 || Number(se) > 59) {
    return false;
  }
  if (oh !== undefined && om !== undefined) {
    const offsetHours = Number(oh);
    const offsetMinutes = Number(om);
    if (offsetMinutes > 59 || offsetHours > 14 || (offsetHours === 14 && offsetMinutes !== 0)) {
      return false;
    }
    // Only the first and last calendar days can cross the DateTimeOffset UTC limits.
    const offset = (offsetHours * 60 + offsetMinutes) * (value.at(-6) === '+' ? 1 : -1);
    const utcMinutes = Number(h) * 60 + Number(mi) - offset;
    if (year === 1 && month === 1 && day === 1 && utcMinutes < 0) return false;
    if (year === 9999 && month === 12 && day === 31 && utcMinutes >= 1440) return false;
  }
  return true;
}

function daysInMonth(year: number, month: number): number {
  if (month === 2) {
    const leap = year % 4 === 0 && (year % 100 !== 0 || year % 400 === 0);
    return leap ? 29 : 28;
  }
  return month === 4 || month === 6 || month === 9 || month === 11 ? 30 : 31;
}

const AVAILABILITY = ['present', 'null', 'absent'] as const;
const VALIDITY = ['unknown', 'valid', 'invalid'] as const;
const FRESHNESS = ['unknown', 'fresh', 'stale', 'neverReceived'] as const;
const FLAGS = ['duplicate', 'outOfOrder', 'outsideExpectedRange', 'sourceTimeUnavailable'] as const;
const DELIVERY = ['everyObservation', 'onChange', 'latest'] as const;
const QUALITY = ['allObservations', 'excludeDuplicates', 'validMeasurements'] as const;
const VALUE_TYPES = [
  'boolean',
  'string',
  'enum',
  'int32',
  'uint32',
  'float32',
  'float64',
  'int64',
  'uint64',
  'decimal',
  'timestamp',
  'array',
  'object',
] as const;

type Json = Record<string, unknown>;

/** Field readers bound to one payload context; every failure throws MoavProtocolError with a JSON path. */
export class Reader {
  constructor(readonly context: string) {}

  fail(path: string, problem: string): never {
    throw new MoavProtocolError(this.context, path, problem);
  }

  object(value: unknown, path: string): Json {
    if (typeof value !== 'object' || value === null || Array.isArray(value)) {
      this.fail(path, 'must be an object');
    }
    return value as Json;
  }

  array(value: unknown, path: string): unknown[] {
    if (!Array.isArray(value)) {
      this.fail(path, 'must be an array');
    }
    return value;
  }

  string(o: Json, key: string, path: string): string {
    const value = o[key];
    if (typeof value !== 'string') {
      this.fail(`${path}.${key}`, 'must be a string');
    }
    return value;
  }

  optionalString(o: Json, key: string, path: string): void {
    if (key in o) {
      this.string(o, key, path);
    }
  }

  boolean(o: Json, key: string, path: string): void {
    if (typeof o[key] !== 'boolean') {
      this.fail(`${path}.${key}`, 'must be a boolean');
    }
  }

  integer(o: Json, key: string, path: string): void {
    if (!Number.isSafeInteger(o[key])) {
      this.fail(`${path}.${key}`, 'must be a safe integer number');
    }
  }

  optionalInteger(o: Json, key: string, path: string): void {
    if (key in o) {
      this.integer(o, key, path);
    }
  }

  optionalNumber(o: Json, key: string, path: string): void {
    if (key in o && finiteJsonNumber(o[key]) === undefined) {
      this.fail(`${path}.${key}`, 'must be a finite number');
    }
  }

  int64(o: Json, key: string, path: string): void {
    const value = o[key];
    if (typeof value !== 'string' || !isInt64String(value)) {
      this.fail(`${path}.${key}`, 'must be a signed 64-bit integer as a canonical decimal string');
    }
  }

  timestamp(o: Json, key: string, path: string): void {
    const value = o[key];
    if (typeof value !== 'string' || !isWireTimestamp(value)) {
      this.fail(`${path}.${key}`, 'must be a valid ISO 8601 timestamp string with Z or an offset');
    }
  }

  optionalTimestamp(o: Json, key: string, path: string): void {
    if (key in o) {
      this.timestamp(o, key, path);
    }
  }

  oneOf(o: Json, key: string, allowed: readonly string[], path: string): void {
    const value = o[key];
    if (typeof value !== 'string' || !allowed.includes(value)) {
      this.fail(`${path}.${key}`, `must be one of ${allowed.join(', ')}`);
    }
  }

  operation(value: unknown, path: string): void {
    const o = this.object(value, path);
    for (const key of ['providerId', 'id', 'description', 'category']) this.string(o, key, path);
    this.integer(o, 'version', path);
    for (const key of ['inputSchema', 'outputSchema']) {
      const schema = this.object(o[key], path + '.' + key);
      this.string(schema, 'schemaId', path + '.' + key);
      this.integer(schema, 'version', path + '.' + key);
    }
    const target = this.object(o['target'], path + '.target');
    this.oneOf(target, 'requirement', ['none', 'optional', 'required'], path + '.target');
    this.stringArray(target, 'entityTypes', path + '.target');
    const timeout = this.object(o['timeout'], path + '.timeout');
    for (const key of ['minimumMs', 'defaultMs', 'maximumMs']) this.integer(timeout, key, path + '.timeout');
    this.boolean(o, 'supportsProgress', path);
    this.boolean(o, 'cancellable', path);
    this.stringArray(o, 'capabilities', path);
    if ('concurrency' in o) {
      const c = this.object(o['concurrency'], path + '.concurrency');
      this.integer(c, 'limit', path + '.concurrency');
      this.optionalString(c, 'group', path + '.concurrency');
    }
  }

  stringArray(o: Json, key: string, path: string, allowed?: readonly string[]): void {
    const items = this.array(o[key], `${path}.${key}`);
    items.forEach((item, i) => {
      if (typeof item !== 'string' || (allowed && !allowed.includes(item))) {
        this.fail(`${path}.${key}[${i}]`, allowed ? `must be one of ${allowed.join(', ')}` : 'must be a string');
      }
    });
  }

  list(o: Json, key: string, path: string, item: (value: unknown, path: string) => void): void {
    this.array(o[key], `${path}.${key}`).forEach((value, i) => item(value, `${path}.${key}[${i}]`));
  }

  optionalList(o: Json, key: string, path: string, item: (value: unknown, path: string) => void): void {
    if (key in o) {
      this.list(o, key, path, item);
    }
  }

  // ---- Contract shapes ----------------------------------------------------------------------------------------------

  streamKey(value: unknown, path: string): void {
    const o = this.object(value, path);
    this.string(o, 'providerId', path);
    this.optionalString(o, 'entityId', path);
    this.string(o, 'signalId', path);
  }

  reportKey(value: unknown, path: string) {
    const o = this.object(value, path);
    this.string(o, 'providerId', path);
    this.optionalString(o, 'entityId', path);
    this.string(o, 'reportId', path);
  }
  reportObservation(value: unknown, path: string) {
    const o = this.object(value, path);
    this.reportKey(o, path);
    for (const k of ['catalogRevision', 'gatewaySessionId', 'observationRef']) this.string(o, k, path);
    for (const k of ['observationId', 'sourceSessionId']) this.optionalString(o, k, path);
    this.integer(o, 'schemaVersion', path);
    this.int64(o, 'ingestionSequence', path);
    this.timestamp(o, 'receivedTimestamp', path);
    this.optionalTimestamp(o, 'sourceTimestamp', path);
    this.oneOf(o, 'validity', VALIDITY, path);
    this.stringArray(o, 'flags', path, FLAGS);
    if (!('data' in o)) this.fail(path, 'missing report data');
    if ('restoredFrom' in o) {
      const origin = this.object(o['restoredFrom'], path);
      this.string(origin, 'gatewaySessionId', path);
      this.int64(origin, 'ingestionSequence', path);
    }
  }
  observation(value: unknown, path: string): void {
    const o = this.object(value, path);
    if ('restoredFrom' in o) {
      const origin = this.object(o['restoredFrom'], `${path}.restoredFrom`);
      this.string(origin, 'gatewaySessionId', `${path}.restoredFrom`);
      this.int64(origin, 'ingestionSequence', `${path}.restoredFrom`);
    }
    for (const key of ['providerId', 'signalId', 'reportId', 'observationRef', 'catalogRevision', 'gatewaySessionId']) {
      this.string(o, key, path);
    }
    this.optionalString(o, 'entityId', path);
    this.int64(o, 'ingestionSequence', path);
    this.optionalTimestamp(o, 'sourceTimestamp', path);
    this.timestamp(o, 'receivedTimestamp', path);
    this.timestamp(o, 'effectiveTimestamp', path);
    this.oneOf(o, 'availability', AVAILABILITY, path);
    this.oneOf(o, 'validity', VALIDITY, path);
    this.stringArray(o, 'flags', path, FLAGS);
    const hasValue = Object.prototype.hasOwnProperty.call(o, 'value');
    switch (o['availability']) {
      case 'present':
        if (!hasValue || o['value'] === null) {
          this.fail(`${path}.value`, "must be present and non-null when availability is 'present'");
        }
        break;
      case 'null':
        if (!hasValue || o['value'] !== null) {
          this.fail(`${path}.value`, "must be null when availability is 'null'");
        }
        break;
      default:
        if (hasValue) {
          this.fail(`${path}.value`, "must be omitted when availability is 'absent'");
        }
    }
  }

  currentState(value: unknown, path: string): void {
    const o = this.object(value, path);
    this.string(o, 'providerId', path);
    this.optionalString(o, 'entityId', path);
    this.string(o, 'signalId', path);
    if ('latest' in o) {
      this.observation(o['latest'], `${path}.latest`);
    }
    if ('lastValid' in o) {
      this.observation(o['lastValid'], `${path}.lastValid`);
    }
    this.oneOf(o, 'freshness', FRESHNESS, path);
    this.timestamp(o, 'evaluatedAt', path);
  }

  envelope(o: Json, path: string): void {
    this.string(o, 'gatewaySessionId', path);
    this.int64(o, 'generation', path);
    this.string(o, 'subscriptionId', path);
    this.integer(o, 'subscriptionRevision', path);
  }

  source(value: unknown, path: string): void {
    const o = this.object(value, path);
    this.string(o, 'providerId', path);
    this.string(o, 'displayName', path);
    this.string(o, 'revision', path);
    this.stringArray(o, 'capabilities', path);
  }

  entity(value: unknown, path: string): void {
    const o = this.object(value, path);
    this.string(o, 'providerId', path);
    this.string(o, 'id', path);
    this.string(o, 'displayName', path);
    this.optionalString(o, 'entityType', path);
    this.optionalString(o, 'description', path);
  }

  report(value: unknown, path: string): void {
    const o = this.object(value, path);
    for (const key of ['providerId', 'id', 'displayName', 'schemaId']) {
      this.string(o, key, path);
    }
    this.integer(o, 'schemaVersion', path);
    this.boolean(o, 'entityScoped', path);
    this.optionalInteger(o, 'expectedIntervalMs', path);
    this.stringArray(o, 'categoryPath', path);
    this.stringArray(o, 'tags', path);
    this.optionalString(o, 'description', path);
  }

  signal(value: unknown, path: string): void {
    const o = this.object(value, path);
    for (const key of ['providerId', 'id', 'reportId', 'valuePath', 'displayName']) {
      this.string(o, key, path);
    }
    this.oneOf(o, 'valueType', VALUE_TYPES, path);
    this.optionalString(o, 'unit', path);
    this.optionalString(o, 'timestampPath', path);
    if ('enumValues' in o) {
      this.stringArray(o, 'enumValues', path);
    }
    if ('expectedRange' in o) {
      const range = this.object(o['expectedRange'], `${path}.expectedRange`);
      this.optionalNumber(range, 'minimum', `${path}.expectedRange`);
      this.optionalNumber(range, 'maximum', `${path}.expectedRange`);
    }
    this.optionalInteger(o, 'expectedIntervalMs', path);
    this.optionalInteger(o, 'staleAfterMs', path);
    this.stringArray(o, 'categoryPath', path);
    this.stringArray(o, 'tags', path);
    this.optionalString(o, 'description', path);
  }
}

const ROOT = '$';

/** Health strings are open sets and unknown members (such as new components) are kept. */
function healthShape(r: Reader, value: unknown, path: string): void {
  const o = r.object(value, path);
  r.string(o, 'status', path);
  const components = r.object(o['components'], `${path}.components`);
  for (const key of ['provider', 'history', 'requests']) r.string(components, key, `${path}.components`);
  r.list(o, 'sources', path, (item, at) => originHealth(r, item, at));
}

function originHealth(r: Reader, value: unknown, path: string): void {
  const o = r.object(value, path);
  for (const key of ['providerId', 'connectivity', 'activity']) r.string(o, key, path);
  r.optionalString(o, 'reasonCode', path);
  r.timestamp(o, 'changedAt', path);
}

export function validateSystemHealth(value: unknown, context = 'SystemHealth'): SystemHealth {
  healthShape(new Reader(context), value, ROOT);
  return value as SystemHealth;
}

export function validateProviderStatus(value: unknown, context = 'ProviderStatus'): ProviderStatus {
  const r = new Reader(context);
  const o = r.object(value, ROOT);
  r.optionalString(o, 'adapterInstanceId', ROOT);
  r.list(o, 'sources', ROOT, (item, path) => originHealth(r, item, path));
  return value as ProviderStatus;
}

export function validateSystemDiagnostics(value: unknown, context = 'SystemDiagnostics'): SystemDiagnostics {
  const r = new Reader(context);
  const o = r.object(value, ROOT);
  const gateway = r.object(o['gateway'], `${ROOT}.gateway`);
  for (const key of [
    'accepted',
    'rejected',
    'duplicates',
    'identityConflicts',
    'outOfOrder',
    'duplicateWindowEvictions',
  ]) {
    r.int64(gateway, key, `${ROOT}.gateway`);
  }
  r.list(o, 'sources', ROOT, (item, path) => {
    const source = r.object(item, path);
    r.string(source, 'providerId', path);
    for (const key of ['attempted', 'suppressed', 'emitted', 'duplicate', 'delayed', 'malformed']) {
      r.int64(source, key, path);
    }
  });
  return value as SystemDiagnostics;
}

export function validateHealthChanged(value: unknown, context = 'HealthChanged'): HealthChanged {
  const r = new Reader(context);
  const o = r.object(value, ROOT);
  r.string(o, 'gatewaySessionId', ROOT);
  r.int64(o, 'generation', ROOT);
  r.string(o, 'subscriptionId', ROOT);
  healthShape(r, o['health'], `${ROOT}.health`);
  return value as HealthChanged;
}

export function validateSystemInfo(value: unknown, context = 'SystemInfo'): SystemInfo {
  const r = new Reader(context);
  const o = r.object(value, ROOT);
  r.string(o, 'gatewayVersion', ROOT);
  r.string(o, 'apiVersion', ROOT);
  r.string(o, 'gatewaySessionId', ROOT);
  r.optionalString(o, 'adapterInstanceId', ROOT);
  r.stringArray(o, 'providerIds', ROOT);
  r.optionalString(o, 'catalogRevision', ROOT);
  r.stringArray(o, 'features', ROOT);
  const limits = r.object(o['limits'], `${ROOT}.limits`);
  for (const key of ['maxSignalStreamsPerConnection', 'maxBatchItems', 'maxBatchDelayMs', 'maxIncomingReportBytes']) {
    r.integer(limits, key, `${ROOT}.limits`);
  }
  return value as SystemInfo;
}

export function validateCatalog(value: unknown, context = 'CatalogManifest'): CatalogManifest {
  const r = new Reader(context);
  const o = r.object(value, ROOT);
  r.string(o, 'apiVersion', ROOT);
  r.string(o, 'revision', ROOT);
  r.string(o, 'adapterInstanceId', ROOT);
  r.optionalList(o, 'operations', ROOT, (v, p) => r.operation(v, p));
  r.list(o, 'sources', ROOT, (v, p) => r.source(v, p));
  r.list(o, 'entities', ROOT, (v, p) => r.entity(v, p));
  r.list(o, 'reports', ROOT, (v, p) => r.report(v, p));
  r.list(o, 'signals', ROOT, (v, p) => r.signal(v, p));
  r.optionalList(o, 'schemas', ROOT, (v, p) => {
    const schema = r.object(v, p);
    r.string(schema, 'schemaId', p);
    r.integer(schema, 'version', p);
    if (!('schema' in schema)) {
      r.fail(`${p}.schema`, 'is required');
    }
  });
  return value as CatalogManifest;
}

type ItemKind = 'signals' | 'entities' | 'reports';
type ItemOf<K extends ItemKind> = K extends 'signals'
  ? SignalDescriptor
  : K extends 'entities'
    ? EntityDescriptor
    : ReportDescriptor;

export function validatePage<K extends ItemKind>(kind: K, value: unknown): Page<ItemOf<K>> {
  const r = new Reader(`Page<${kind}>`);
  const o = r.object(value, ROOT);
  const item =
    kind === 'signals'
      ? (v: unknown, p: string) => r.signal(v, p)
      : kind === 'entities'
        ? (v: unknown, p: string) => r.entity(v, p)
        : (v: unknown, p: string) => r.report(v, p);
  r.list(o, 'items', ROOT, item);
  r.optionalString(o, 'nextCursor', ROOT);
  r.boolean(o, 'hasMore', ROOT);
  r.optionalString(o, 'revision', ROOT);
  if (o['hasMore'] === true && typeof o['nextCursor'] !== 'string') {
    r.fail(`${ROOT}.nextCursor`, 'is required when hasMore is true');
  }
  return value as Page<ItemOf<K>>;
}

export function validateCurrentSignals(value: unknown): CurrentSignalsResult {
  const r = new Reader('CurrentSignalsResult');
  const o = r.object(value, ROOT);
  r.string(o, 'gatewaySessionId', ROOT);
  r.string(o, 'catalogRevision', ROOT);
  r.list(o, 'items', ROOT, (v, p) => r.currentState(v, p));
  return value as CurrentSignalsResult;
}

export function validateCurrentReports(value: unknown): CurrentReportsResult {
  const r = new Reader('CurrentReportsResult');
  const o = r.object(value, ROOT);
  r.string(o, 'gatewaySessionId', ROOT);
  r.string(o, 'catalogRevision', ROOT);
  r.list(o, 'items', ROOT, (v, p) => {
    r.reportKey(v, p);
    const state = r.object(v, p);
    if ('latest' in state) r.reportObservation(state['latest'], `${p}.latest`);
  });
  return value as CurrentReportsResult;
}

export function validateSchemaDescriptor(value: unknown): SchemaDescriptor {
  const r = new Reader('SchemaDescriptor');
  const o = r.object(value, ROOT);
  r.string(o, 'schemaId', ROOT);
  r.integer(o, 'version', ROOT);
  if (!('schema' in o)) r.fail(`${ROOT}.schema`, 'is required');
  return value as SchemaDescriptor;
}

export function validateDescriptor<K extends ItemKind>(kind: K, value: unknown): ItemOf<K> {
  const r = new Reader(kind);
  if (kind === 'signals') r.signal(value, ROOT);
  else if (kind === 'entities') r.entity(value, ROOT);
  else r.report(value, ROOT);
  return value as ItemOf<K>;
}

export function validateSubscriptionAck(value: unknown, reports = false): SubscriptionAck {
  const r = new Reader('SubscriptionAck');
  const o = r.object(value, ROOT);
  r.string(o, 'gatewaySessionId', ROOT);
  r.int64(o, 'generation', ROOT);
  r.string(o, 'subscriptionId', ROOT);
  r.integer(o, 'revision', ROOT);
  r.boolean(o, 'accepted', ROOT);
  if ('effective' in o) {
    const path = `${ROOT}.effective`;
    const effective = r.object(o['effective'], path);
    r.oneOf(effective, 'delivery', DELIVERY, path);
    r.optionalInteger(effective, 'intervalMs', path);
    r.oneOf(effective, 'qualityPolicy', QUALITY, path);
    r.boolean(effective, 'includeSnapshot', path);
  }
  r.list(o, 'rejections', ROOT, (v, p) => {
    const rejection = r.object(v, p);
    if (reports) r.reportKey(rejection['stream'], p);
    else r.streamKey(rejection['stream'], `${p}.stream`);
    r.string(rejection, 'code', p);
    r.string(rejection, 'detail', p);
  });
  return value as SubscriptionAck;
}

export function validateSnapshotChunk(value: unknown): SnapshotChunk {
  const r = new Reader('Snapshot');
  const o = r.object(value, ROOT);
  r.envelope(o, ROOT);
  r.int64(o, 'boundarySequence', ROOT);
  r.list(o, 'states', ROOT, (v, p) => r.currentState(v, p));
  return value as SnapshotChunk;
}

export function validateSnapshotComplete(value: unknown): SnapshotComplete {
  const r = new Reader('SnapshotComplete');
  const o = r.object(value, ROOT);
  r.envelope(o, ROOT);
  r.int64(o, 'boundarySequence', ROOT);
  return value as SnapshotComplete;
}

export function validateSignalBatch(value: unknown): SignalBatch {
  const r = new Reader('SignalBatch');
  const o = r.object(value, ROOT);
  r.envelope(o, ROOT);
  r.int64(o, 'batchSequence', ROOT);
  r.list(o, 'observations', ROOT, (v, p) => r.observation(v, p));
  return value as SignalBatch;
}

export function validateDeliveryGap(value: unknown): DeliveryGap {
  const r = new Reader('DeliveryGap');
  const o = r.object(value, ROOT);
  r.envelope(o, ROOT);
  r.int64(o, 'afterBatchSequence', ROOT);
  r.int64(o, 'lost', ROOT);
  r.string(o, 'reason', ROOT);
  r.boolean(o, 'closed', ROOT);
  if (o['closed'] !== true) throw new MoavProtocolError('DeliveryGap', '$.closed', 'M1 requires a closing gap');
  return value as DeliveryGap;
}

/** Validates one signal observation (exported for consumers that receive observations from elsewhere). */
export function validateSignalObservation(value: unknown): SignalObservation {
  new Reader('SignalObservation').observation(value, ROOT);
  return value as SignalObservation;
}

/** Validates one current signal state. */
export function validateCurrentSignalState(value: unknown): CurrentSignalState {
  new Reader('CurrentSignalState').currentState(value, ROOT);
  return value as CurrentSignalState;
}

/** Validates a stream key. */
export function validateStreamKey(value: unknown): StreamKey {
  new Reader('StreamKey').streamKey(value, ROOT);
  return value as StreamKey;
}

/** Best-effort subscription ID of an (invalid) hub envelope, for routing a protocol fault. */
export function envelopeSubscriptionId(value: unknown): string | undefined {
  if (typeof value === 'object' && value !== null && typeof (value as Json)['subscriptionId'] === 'string') {
    return (value as Json)['subscriptionId'] as string;
  }
  return undefined;
}

// ---- Logical value representations (contracts.md "Value semantics") ---------------------------------------------------

const UINT64 = /^(?:0|[1-9]\d{0,19})$/;
const UINT64_MAX = '18446744073709551615';
/** Invariant decimal string: optional minus, integer part without leading zeros, optional fraction; no exponent. */
const DECIMAL = /^(-?)(0|[1-9]\d*)(?:\.(\d+))?$/;

/** True for a canonical unsigned 64-bit decimal string (`0`..`18446744073709551615`), compared as text. */
export function isUint64String(value: string): boolean {
  return UINT64.test(value) && (value.length < 20 || value <= UINT64_MAX);
}

/** The gateway validates invariant decimal syntax and preserves every digit, without a scale limit. */
export function isDecimalString(value: string): boolean {
  return DECIMAL.test(value);
}

/** A JSON number as delivered by the lossless parser: a plain finite `number` or a `LosslessNumber`. */
function finiteJsonNumber(value: unknown): number | undefined {
  if (typeof value === 'number') {
    return Number.isFinite(value) ? value : undefined;
  }
  if (isLosslessNumber(value)) {
    const approximate = value.toNumber();
    return Number.isFinite(approximate) ? approximate : undefined;
  }
  return undefined;
}

/** Returns why `value` does not match the wire representation of `descriptor.valueType`, or undefined when it does. */
export function representationProblem(value: unknown, descriptor: SignalDescriptor): string | undefined {
  switch (descriptor.valueType) {
    case 'boolean':
      return typeof value === 'boolean' ? undefined : 'must be a JSON boolean (valueType boolean)';
    case 'string':
      return typeof value === 'string' ? undefined : 'must be a JSON string (valueType string)';
    case 'enum':
      if (typeof value !== 'string') {
        return 'must be a JSON string (valueType enum)';
      }
      return descriptor.enumValues === undefined || descriptor.enumValues.includes(value)
        ? undefined
        : `must be one of the declared enum values (${descriptor.enumValues.join(', ')})`;
    case 'int32':
      // LosslessNumber never fits: any integer beyond 2^53 is out of range and fractions are not integers.
      return typeof value === 'number' &&
        Number.isInteger(value) &&
        !Object.is(value, -0) &&
        value >= -2147483648 &&
        value <= 2147483647
        ? undefined
        : 'must be a JSON integer in the int32 range';
    case 'uint32':
      return typeof value === 'number' &&
        Number.isInteger(value) &&
        !Object.is(value, -0) &&
        value >= 0 &&
        value <= 4294967295
        ? undefined
        : 'must be a JSON integer in the uint32 range';
    case 'float32': {
      // A LosslessNumber is still a JSON number (e.g. a float written with more digits than a double keeps).
      const number = finiteJsonNumber(value);
      return number !== undefined && Number.isFinite(Math.fround(number))
        ? undefined
        : 'must be a finite JSON number in the float32 range';
    }
    case 'float64':
      // Large integral doubles (e.g. 1E+300) arrive as LosslessNumber by design.
      return finiteJsonNumber(value) !== undefined ? undefined : 'must be a finite JSON number (valueType float64)';
    case 'int64':
      return typeof value === 'string' && isInt64String(value)
        ? undefined
        : 'must be a signed 64-bit integer as a canonical decimal string (valueType int64)';
    case 'uint64':
      return typeof value === 'string' && isUint64String(value)
        ? undefined
        : 'must be an unsigned 64-bit integer as a canonical decimal string (valueType uint64)';
    case 'decimal':
      return typeof value === 'string' && isDecimalString(value)
        ? undefined
        : 'must be an exact decimal as an invariant decimal string (valueType decimal)';
    case 'timestamp':
      return typeof value === 'string' && isWireTimestamp(value)
        ? undefined
        : 'must be an ISO 8601 timestamp string (valueType timestamp)';
    case 'array':
      return Array.isArray(value) ? undefined : 'must be a JSON array (valueType array)';
    case 'object':
      return typeof value === 'object' && value !== null && !Array.isArray(value) && !isLosslessNumber(value)
        ? undefined
        : 'must be a JSON object (valueType object)';
  }
}

/** Throws MoavProtocolError when a present value does not match its descriptor's wire representation. */
export function checkObservationValue(
  observation: SignalObservation,
  descriptor: SignalDescriptor,
  context: string,
  path: string,
): void {
  if (observation.availability !== 'present') {
    return;
  }
  if ((descriptor.valueType === 'int32' || descriptor.valueType === 'uint32') && hasNonIntegerToken(observation)) {
    throw new MoavProtocolError(context, path + '.value', 'must be a plain integer literal');
  }
  const problem = representationProblem(observation.value, descriptor);
  if (problem) {
    throw new MoavProtocolError(context, `${path}.value`, problem);
  }
}

/** Stream identity of a key or observation as text; an absent or null entity is the same stream. */
export function streamIdentity(key: { providerId: string; entityId?: string | null; signalId: string }): string {
  return `${key.providerId}\u0000${key.entityId ?? ''}\u0000${key.signalId}`;
}
