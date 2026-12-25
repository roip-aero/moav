// Invented history responses for the history tests.
import type { HistoryAvailability, NumericBucket, SignalHistoryPage, SignalObservation, StreamKey } from '@moav/client';

export function at(second: number): string {
  return `2026-01-01T00:00:${String(second).padStart(2, '0')}.0000000Z`;
}

export function observed(value: unknown, second: number, extra: Partial<SignalObservation> = {}): SignalObservation {
  return {
    providerId: 'test.source',
    signalId: 'test.number',
    reportId: 'test.report',
    observationRef: `ref-${second}`,
    catalogRevision: 'test-r1',
    gatewaySessionId: 'session-1',
    ingestionSequence: String(second),
    receivedTimestamp: at(second),
    effectiveTimestamp: at(second),
    availability: 'present',
    validity: 'valid',
    flags: [],
    value,
    ...extra,
  };
}

export function item(value: unknown, second: number) {
  return {
    observation: observed(value, second),
    position: { lineage: 'l', token: String(second) },
    timestamp: at(second),
    usedReceiptFallback: false,
  };
}

export function metadata(
  status: 'complete' | 'partial' | 'unknown' = 'complete',
  gaps: HistoryAvailability['receiptCoverage']['gaps'] = [],
): HistoryAvailability {
  return {
    committedPosition: { lineage: 'l', token: '100' },
    recordingLagMs: 0,
    degraded: false,
    receiptCoverage: { requested: { from: at(0), to: at(59) }, status, gaps, covered: [] },
  };
}

export const STREAM: StreamKey = { providerId: 'test.source', signalId: 'test.number' };

export function page(
  series: Partial<SignalHistoryPage['items'][number]> = {},
  extra: Partial<SignalHistoryPage> = {},
): SignalHistoryPage {
  return {
    items: [{ stream: STREAM, items: [], ...series }],
    metadata: metadata(),
    hasMore: false,
    missingSourceCount: 0,
    ...extra,
  };
}

export function bucket(second: number, values?: readonly [number, number, string]): NumericBucket {
  const counts = {
    valid: 0,
    invalid: 0,
    unknown: 0,
    present: 0,
    null: 0,
    absent: 0,
    duplicate: 0,
    outOfOrder: 0,
    outsideExpectedRange: 0,
    sourceTimeUnavailable: 0,
  };
  const base = { from: at(second), to: at(second + 1), qualityCounts: counts };
  if (!values) {
    return { ...base, totalCount: 0, validCount: 0 };
  }
  const [min, max, average] = values;
  return {
    ...base,
    totalCount: 2,
    validCount: 2,
    minimum: item(min, second),
    maximum: item(max, second),
    first: item(min, second),
    last: item(max, second),
    average,
  };
}
