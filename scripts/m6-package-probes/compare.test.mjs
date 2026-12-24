// Run with: node --test scripts/m6-package-probes/
import assert from 'node:assert/strict';
import { test } from 'node:test';
/* global structuredClone */
import { differences, normalize } from './compare.mjs';

const time = (slot) => `2000-01-01T00:00:00.${String(slot * 200).padStart(3, '0')}0000Z`;

function document() {
  const report = (slot) => ({
    providerId: 'x.source',
    entityId: 'one',
    reportId: 'x.report',
    catalogRevision: 'r1',
    schemaVersion: 1,
    sourceSessionId: 'run-1',
    observationId: `one-${slot}`,
    gatewaySessionId: 'gw-1',
    ingestionSequence: String(slot),
    observationRef: `occ-${slot}`,
    sourceTimestamp: time(slot),
    receivedTimestamp: time(slot),
    data: { level: slot * 10 },
    validity: 'valid',
    flags: [],
  });
  const signal = (slot) => ({
    providerId: 'x.source',
    entityId: 'one',
    signalId: 'x.level',
    reportId: 'x.report',
    observationRef: `occ-${slot}`,
    catalogRevision: 'r1',
    gatewaySessionId: 'gw-1',
    ingestionSequence: String(slot),
    sourceTimestamp: time(slot),
    receivedTimestamp: time(slot),
    effectiveTimestamp: time(slot),
    value: slot * 10,
    availability: 'present',
    validity: 'valid',
    flags: [],
  });
  const state = { signalId: 'x.level', entityId: 'one', latest: signal(2), lastValid: signal(2) };
  return {
    discovery: {
      catalog: {
        sources: [],
        entities: [],
        reports: [],
        signals: [{ id: 'x.level', valuePath: '/level' }],
        schemas: [],
      },
      operations: [],
    },
    selection: { entityIds: ['one'], signalIds: ['x.level'] },
    streams: { signalSnapshot: [state], signals: [signal(2)], reportSnapshot: [], reports: [report(2)] },
    current: { signals: [state], reports: [{ latest: report(2) }] },
    history: {
      reports: [report(1), report(2)],
      signals: [signal(1), signal(2)],
      parent: { observationRef: 'occ-2', reportId: 'x.report', schemaId: 's', schemaVersion: 1 },
    },
    operation: null,
  };
}

const options = { slots: 2, intervalMs: 200 };

test('normalizes by source slot and drops nondeterministic fields', () => {
  const result = normalize(document(), options);
  assert.deepEqual(result.reports, { 'one#1': { level: 10 }, 'one#2': { level: 20 } });
  assert.equal(result.signals['one#2/x.level'].value, 20);
  assert.doesNotMatch(JSON.stringify(result), /occ-|gw-1|run-1|2000-01-01/);
});

for (const [name, change, problem] of [
  ['a numeric ingestion sequence', (d) => (d.history.reports[0].ingestionSequence = 1), /ingestionSequence/],
  ['a local timestamp', (d) => (d.history.reports[0].receivedTimestamp = '2000-01-01 00:00:00'), /receivedTimestamp/],
  ['a live value unlike its history', (d) => (d.streams.signals[0].value = 21), /history/],
  ['a signal unlike its parent report', (d) => (d.history.signals[0].value = 11), /parent/],
  ['a missing slot', (d) => d.history.reports.shift(), /slot/],
  ['a stream never observed', (d) => (d.selection.signalIds = ['x.level', 'x.other']), /x\.other/],
]) {
  test(`rejects ${name}`, () => {
    const changed = structuredClone(document());
    change(changed);
    // A missing slot means neither its report nor its signals are in history.
    if (name === 'a missing slot') changed.history.signals.shift();
    assert.throws(() => normalize(changed, options), problem);
  });
}

test('differences name the path and ignore key order', () => {
  assert.deepEqual(differences({ a: 1, b: [2] }, { b: [2], a: 1 }), []);
  assert.deepEqual(differences({ a: { b: 1 } }, { a: { b: 2 } }), ['$.a.b: 1 <> 2']);
});
