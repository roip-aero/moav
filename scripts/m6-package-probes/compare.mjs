// Checks what an example observed and reduces it to the deterministic part. Wire representations of IDs, sequences and
// timestamps are validated, then left out: observations are identified by entity and source slot instead.
import assert from 'node:assert/strict';
import { isDeepStrictEqual } from 'node:util';

const TIMESTAMP = /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d{1,7})?(Z|\+00:00)$/;
const DECIMAL = /^(0|[1-9]\d*)$/;

function text(owner, key, pattern = /\S/) {
  const value = owner[key];
  assert.ok(typeof value === 'string' && pattern.test(value), `bad ${key}: ${JSON.stringify(value)}`);
}

function wire(observation) {
  for (const key of ['providerId', 'reportId', 'observationRef', 'gatewaySessionId', 'catalogRevision']) {
    text(observation, key);
  }
  text(observation, 'ingestionSequence', DECIMAL);
  text(observation, 'receivedTimestamp', TIMESTAMP);
  text(observation, 'sourceTimestamp', TIMESTAMP);
}

const pointer = (data, path) =>
  path
    .split('/')
    .slice(1)
    .reduce((node, part) => node?.[part.replaceAll('~1', '/').replaceAll('~0', '~')], data);

export function normalize(document, { slots, intervalMs }) {
  const { discovery, selection, streams, current, history, operation } = document;
  const reports = new Map();
  const slotsByRef = new Map();
  const bySlot = new Map();
  for (const report of history.reports) {
    wire(report);
    text(report, 'sourceSessionId');
    const slot = Number(report.observationId.slice(report.entityId.length + 1));
    assert.equal(report.observationId, `${report.entityId}-${slot}`, 'observationId does not name its slot');
    assert.ok(!reports.has(report.observationRef), `history repeats ${report.observationRef}`);
    const key = `${report.entityId}#${slot}`;
    reports.set(report.observationRef, report);
    slotsByRef.set(report.observationRef, key);
    bySlot.set(key, report);
  }

  const signals = new Map();
  for (const signal of history.signals) {
    wire(signal);
    text(signal, 'effectiveTimestamp', TIMESTAMP);
    const parent = reports.get(signal.observationRef);
    assert.ok(parent, `signal ${signal.signalId} has no parent report in history`);
    const descriptor = discovery.catalog.signals.find((s) => s.id === signal.signalId);
    const value = pointer(parent.data, descriptor.valuePath);
    assert.ok(
      signal.availability === 'absent'
        ? value === undefined && !('value' in signal)
        : 'value' in signal && isDeepStrictEqual(signal.value, value),
      `signal ${signal.signalId} differs from its parent report at ${descriptor.valuePath}`,
    );
    signals.set(`${signal.observationRef}/${signal.signalId}`, signal);
  }

  // Everything seen live or as current state must be the same observation that history holds.
  const sameAsHistory = (observed, recorded, what) => {
    assert.ok(
      recorded && differences(observed, recorded).length === 0,
      `${what} differs from history: ${recorded ? differences(observed, recorded).join('; ') : 'not recorded'}`,
    );
  };
  const states = [...streams.signalSnapshot, ...current.signals];
  const observed = [...streams.signals, ...states.flatMap((s) => [s.latest, s.lastValid].filter(Boolean))];
  for (const signal of observed) {
    sameAsHistory(signal, signals.get(`${signal.observationRef}/${signal.signalId}`), `signal ${signal.signalId}`);
  }
  const observedReports = [
    ...streams.reports,
    ...[...streams.reportSnapshot, ...current.reports].flatMap((s) => (s.latest ? [s.latest] : [])),
  ];
  for (const report of observedReports) {
    sameAsHistory(report, reports.get(report.observationRef), `report ${report.observationRef}`);
  }

  assert.ok(streams.signals.length && streams.reports.length, 'no live observations');
  assert.ok(current.signals.every((s) => s.latest) && current.reports.every((s) => s.latest), 'missing current state');
  for (const entityId of selection.entityIds) {
    for (const signalId of selection.signalIds) {
      const seen = observed.some((s) => (s.entityId ?? null) === entityId && s.signalId === signalId);
      assert.ok(seen, `stream ${entityId}/${signalId} was never observed`);
    }
  }
  assert.equal(new Set([...history.reports, ...observed].map((o) => o.gatewaySessionId)).size, 1, 'mixed sessions');

  const stableReports = {};
  const stableSignals = {};
  for (const entityId of selection.entityIds) {
    for (let slot = 1; slot <= slots; slot++) {
      const key = `${entityId}#${slot}`;
      const report = bySlot.get(key);
      assert.ok(report, `history lacks source slot ${key}`);
      if (slot > 1) {
        const step =
          Date.parse(report.sourceTimestamp) - Date.parse(bySlot.get(`${entityId}#${slot - 1}`).sourceTimestamp);
        assert.equal(step, intervalMs, `source time between slots at ${key}`);
      }
      assert.deepEqual([report.validity, report.flags], ['valid', []], `quality of ${key}`);
      stableReports[key] = report.data;
      for (const signalId of selection.signalIds) {
        const signal = signals.get(`${report.observationRef}/${signalId}`);
        assert.ok(signal, `history lacks ${signalId} of slot ${key}`);
        const { availability, validity, flags } = signal;
        stableSignals[`${key}/${signalId}`] = {
          availability,
          validity,
          flags,
          ...('value' in signal ? { value: signal.value } : {}),
        };
      }
    }
  }

  assert.ok(slotsByRef.has(history.parent.observationRef), 'parent lookup returned an unrecorded report');
  const { reportId, schemaId, schemaVersion } = history.parent;
  return {
    catalog: { ...discovery.catalog, operations: discovery.operations },
    selection,
    parent: { reportId, schemaId, schemaVersion },
    reports: stableReports,
    signals: stableSignals,
    operation: operation && normalizeOperation(operation),
  };
}

function normalizeOperation(operation) {
  text(operation, 'requestId');
  text(operation, 'revision', /^[1-9]\d*$/);
  for (const key of ['acceptedAt', 'updatedAt', 'deadline']) text(operation, key, TIMESTAMP);
  text(operation.outcome, 'completedAt', TIMESTAMP);
  const { providerId, operationId, operationVersion, entityId, status, input, outcome } = operation;
  const { result, effectUncertain } = outcome;
  return { providerId, operationId, operationVersion, entityId, status, input, result, effectUncertain };
}

/** Compares normalized output with the shared catalog and expected-value fixtures. */
export function expectedFrom(catalogFixture, expected) {
  const signals = {};
  for (const [key, data] of Object.entries(expected.reports)) {
    for (const signalId of expected.selection.signalIds) {
      const value = pointer(data, catalogFixture.signals.find((s) => s.id === signalId).valuePath);
      signals[`${key}/${signalId}`] = {
        availability: value === undefined ? 'absent' : value === null ? 'null' : 'present',
        validity: 'valid',
        flags: [],
        ...(value === undefined ? {} : { value }),
      };
    }
  }
  const { sources, entities, reports, signals: descriptors, schemas, operations } = catalogFixture;
  return {
    catalog: {
      apiVersion: '1.0',
      revision: catalogFixture.revision,
      adapterInstanceId: 'synthetic-uav-a',
      sources,
      entities,
      reports,
      signals: descriptors,
      schemas,
      operations,
    },
    selection: expected.selection,
    parent: expected.parent,
    reports: expected.reports,
    signals,
    operation: expected.operation.expected,
  };
}

/** Paths at which two JSON values differ (at most 20). */
export function differences(a, b, path = '$', found = []) {
  if (found.length >= 20 || isDeepStrictEqual(a, b)) return found;
  if (a && b && typeof a === 'object' && typeof b === 'object') {
    for (const key of new Set([...Object.keys(a), ...Object.keys(b)])) {
      differences(a[key], b[key], `${path}.${key}`, found);
    }
  } else {
    found.push(`${path}: ${JSON.stringify(a)?.slice(0, 200)} <> ${JSON.stringify(b)?.slice(0, 200)}`);
  }
  return found;
}
