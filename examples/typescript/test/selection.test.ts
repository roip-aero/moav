import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { CatalogManifest, OperationDescriptor, ReportDescriptor, SignalDescriptor } from '@moav/client';
import { reportStreams, selectOperation, selectStreams, signalStreams } from '../src/selection.js';

const report = (id: string, entityScoped = true): ReportDescriptor => ({
  providerId: 'one.source',
  id,
  displayName: id,
  schemaId: id,
  schemaVersion: 1,
  entityScoped,
  categoryPath: [],
  tags: [],
});

const signal = (id: string, reportId: string, valueType: SignalDescriptor['valueType']): SignalDescriptor => ({
  providerId: 'one.source',
  id,
  reportId,
  valuePath: '/v',
  valueType,
  displayName: id,
  categoryPath: [],
  tags: [],
});

const operation = (
  id: string,
  capability: string,
  requirement: 'none' | 'optional' | 'required',
  entityTypes: string[] = [],
): OperationDescriptor => ({
  providerId: 'one.source',
  id,
  version: 1,
  description: id,
  category: 'test',
  capabilities: [capability],
  inputSchema: { schemaId: 'in', version: 1 },
  outputSchema: { schemaId: 'out', version: 1 },
  target: { requirement, entityTypes },
  timeout: { minimumMs: 100, defaultMs: 1000, maximumMs: 2000 },
  supportsProgress: false,
  cancellable: false,
});

const catalog = (reports: ReportDescriptor[], signals: SignalDescriptor[]): CatalogManifest => ({
  apiVersion: '1.0',
  revision: 'r1',
  adapterInstanceId: 'adapter',
  sources: [{ providerId: 'one.source', displayName: 'One', revision: 'r1', capabilities: [] }],
  entities: [
    { providerId: 'one.source', id: 'first', displayName: 'First', entityType: 'kind-a' },
    { providerId: 'one.source', id: 'second', displayName: 'Second', entityType: 'kind-b' },
    { providerId: 'one.source', id: 'third', displayName: 'Third', entityType: 'kind-b' },
  ],
  reports,
  signals,
});

test('selects the report of the first numeric signal with all its signals', () => {
  const selection = selectStreams(
    catalog(
      [report('one.text'), report('one.mixed')],
      [
        signal('one.label', 'one.text', 'string'),
        signal('one.flag', 'one.mixed', 'boolean'),
        signal('one.count', 'one.mixed', 'int32'),
      ],
    ),
    2,
  );
  assert.equal(selection.report.id, 'one.mixed');
  assert.deepEqual(
    selection.signals.map((item) => item.id),
    ['one.flag', 'one.count'],
  );
  assert.deepEqual(selection.entityIds, ['first', 'second']);
  assert.equal(signalStreams(selection).length, 4);
  assert.equal(reportStreams(selection).length, 2);
});

test('a source-level report has one stream without an entity', () => {
  const selection = selectStreams(
    catalog([report('one.status', false)], [signal('one.depth', 'one.status', 'float64')]),
    2,
  );
  assert.deepEqual(selection.entityIds, [null]);
  assert.deepEqual(reportStreams(selection), [{ providerId: 'one.source', reportId: 'one.status' }]);
});

test('a catalog without a numeric signal is an error', () => {
  const text = catalog([report('one.text')], [signal('one.label', 'one.text', 'string')]);
  assert.throws(() => selectStreams(text, 2), /numeric/);
});

test('selects an operation by capability with an allowed target', () => {
  const chosen = selectOperation(
    catalog([], []),
    [operation('one.other', 'other', 'none'), operation('one.sample', 'wanted', 'required', ['kind-b'])],
    'one.source',
    'wanted',
  );
  assert.equal(chosen.operation.id, 'one.sample');
  assert.equal(chosen.entityId, 'second');
});

test('operations that need no target get none', () => {
  for (const requirement of ['none', 'optional'] as const) {
    const chosen = selectOperation(catalog([], []), [operation('one.run', 'w', requirement)], 'one.source', 'w');
    assert.equal(chosen.entityId, null);
  }
});

test('a missing capability is an error', () => {
  assert.throws(() => selectOperation(catalog([], []), [], 'one.source', 'wanted'), /wanted/);
});
