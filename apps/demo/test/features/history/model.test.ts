import { LosslessNumber, MoavApiError, MoavConnectionError } from '@moav/client';
import { describe, expect, it } from 'vitest';
import {
  NO_FLAG_FILTERS,
  buildExportRequest,
  buildQuery,
  bucketDomain,
  classifyFailure,
  coverageWarnings,
  exactJson,
  intervalProblem,
  modeProblem,
  pageIsEmpty,
  plotBuckets,
  segments,
  streamOptions,
  transitionRows,
  valueText,
} from '../../../src/features/history/model';
import type { QueryCriteria } from '../../../src/features/history/model';
import { CATALOG } from '../../catalog-fixture';
import { STREAM, at, bucket, item, metadata, observed, page } from './fixtures';

const criteria: QueryCriteria = {
  streams: [STREAM],
  from: at(0),
  to: at(30),
  timeBasis: 'source',
  mode: 'raw',
  qualityPolicy: 'excludeDuplicates',
  flags: { duplicate: 'hide', outOfOrder: 'only', sourceTimeUnavailable: 'any' },
  bucketCount: 60,
};

describe('queries', () => {
  it('builds a bounded raw query with the flag filters', () => {
    expect(buildQuery(criteria)).toEqual({
      streams: [STREAM],
      from: at(0),
      to: at(30),
      timeBasis: 'source',
      mode: 'raw',
      qualityPolicy: 'excludeDuplicates',
      requiredFlags: ['outOfOrder'],
      excludedFlags: ['duplicate'],
      limit: 200,
    });
  });

  it('derives a bucket width and asks for the previous state of transitions', () => {
    expect(buildQuery({ ...criteria, mode: 'numericBuckets' })).toMatchObject({ bucketWidthMs: 500 });
    expect(buildQuery({ ...criteria, mode: 'stateTransitions' })).toMatchObject({ includePrevious: true });
  });

  it('exports the same selection without paging members', () => {
    const request = buildExportRequest({ ...criteria, flags: NO_FLAG_FILTERS }, 'zip');
    expect(Object.keys(request).sort()).toEqual(['format', 'from', 'qualityPolicy', 'streams', 'timeBasis', 'to']);
  });

  it('accepts only an ordered UTC interval', () => {
    expect(intervalProblem(at(0), at(1))).toBeNull();
    expect(intervalProblem('2026-01-01T00:00Z', '2026-01-01T00:01Z')).toBeNull();
    expect(intervalProblem('2026-01-01T00:00:00', at(1))).toContain('UTC');
    expect(intervalProblem(at(1), at(1))).toContain('before');
  });

  it('offers one stream per entity and limits modes by value type', () => {
    const options = streamOptions(CATALOG);
    expect(options.length).toBeGreaterThan(0);
    expect(new Set(options.map((o) => o.value)).size).toBe(options.length);
    const text = options.filter((o) => o.signal.valueType === 'boolean' || o.signal.valueType === 'enum');
    expect(modeProblem(text, 'raw')).toBeNull();
    if (text.length) {
      expect(modeProblem(text, 'numericBuckets')).toContain('numeric');
    }
  });
});

describe('results', () => {
  it('lists transitions with the previous value, starting from the state before the interval', () => {
    const rows = transitionRows(page({ items: [item('b', 2), item('c', 3)], previous: item('a', 1) }));
    expect(rows.map((r) => [r.previous?.value, r.observation.value])).toEqual([
      ['a', 'b'],
      ['b', 'c'],
    ]);
    expect(transitionRows(page({ items: [item('a', 1)] }))[0]?.previous).toBeUndefined();
  });

  it('keeps empty buckets as gaps in the plot', () => {
    const buckets = [bucket(0, [1, 3, '2']), bucket(1), bucket(2, [5, 5, '5'])];
    const plots = plotBuckets(buckets, bucketDomain(buckets), 300, 100);
    expect(plots.map((p) => p.y === null)).toEqual([false, true, false]);
    expect(segments(plots).map((run) => run.length)).toEqual([1, 1]);
    expect(plots[0]?.y?.min).toBe(100);
    expect(plots[2]?.y?.max).toBe(0);
    expect(pageIsEmpty(page({ buckets: [bucket(0)] }))).toBe(true);
    expect(pageIsEmpty(page({ buckets }))).toBe(false);
  });

  it('shows exact numbers, explicit null and absence', () => {
    expect(exactJson({ a: new LosslessNumber('12345678901234567890.5'), b: [] })).toBe(
      '{\n  "a": 12345678901234567890.5,\n  "b": []\n}',
    );
    expect(valueText(observed(null, 1, { availability: 'null' }), 'count')).toBe('null');
    expect(valueText(observed(undefined, 1, { availability: 'absent' }))).toBe('(absent)');
    expect(valueText(observed('9223372036854775807', 1), 'count')).toBe('9223372036854775807 count');
  });
});

describe('coverage warnings', () => {
  const gap = (reason: string) => ({ interval: { from: at(1), to: at(2) }, reason, uncertain: false });

  it('is silent for complete coverage', () => {
    expect(coverageWarnings(metadata(), 0)).toEqual([]);
  });

  it('separates partial coverage, recording gaps and retention', () => {
    const warnings = coverageWarnings(metadata('partial', [gap('queueOverflow'), gap('retention')]), 2);
    expect(warnings.map((w) => w.id)).toEqual(['partial', 'gap', 'expired', 'missingSource']);
    expect(new Set(warnings.map((w) => w.title)).size).toBe(4);
    expect(coverageWarnings(metadata('partial', [gap('diskPressure')]), 0).map((w) => w.id)).toEqual([
      'partial',
      'expired',
    ]);
    expect(coverageWarnings(metadata('unknown'), 0).map((w) => w.id)).toEqual(['unknown']);
  });
});

describe('failures', () => {
  const api = (status: number, code?: string, errors?: unknown) =>
    new MoavApiError(status, { ...(code ? { code } : {}), ...(errors ? { errors } : {}) });

  it.each([
    [api(503, 'HISTORY_DISABLED'), 'disabled'],
    [api(503, 'HISTORY_UNAVAILABLE'), 'unavailable'],
    [new MoavConnectionError('down'), 'unavailable'],
    [api(429, 'HISTORY_QUERY_LIMIT'), 'limit'],
    [api(400, 'VALIDATION_FAILED', { limit: ['Narrow it.'] }), 'limit'],
    [api(410, 'CURSOR_EXPIRED'), 'cursor'],
    [api(410, 'PARENT_EXPIRED'), 'parent'],
    [api(400, 'VALIDATION_FAILED'), 'invalid'],
    [new Error('boom'), 'error'],
  ])('%s is shown as %s with a next step', (error, kind) => {
    const failure = classifyFailure(error);
    expect(failure.kind).toBe(kind);
    expect(failure.action).not.toBe('');
  });
});
