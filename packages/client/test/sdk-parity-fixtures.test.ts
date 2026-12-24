import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { CommunicationClient, observationValue, parseJson, validateCatalog } from '../src/index.js';
import type { CurrentSignalsResult } from '../src/index.js';
import type { components } from '../src/generated/rest.js';
import { byPath, FakeFetch, json } from './helpers/fakes.js';
import { repoRoot } from './helpers/gateway.js';

type Schemas = components['schemas'];

interface TypedRead {
  readonly name: string;
  readonly entityId: string;
  readonly signalId: string;
  readonly requestedType: string;
  readonly schemaVersion: number;
  readonly outcome: string;
  readonly value?: unknown;
  readonly lastValid?: unknown;
}

function found<T>(item: T | undefined): T {
  if (item === undefined) throw new Error('Missing fixture item');
  return item;
}

function load(name: string): unknown {
  return parseJson(readFileSync(join(repoRoot, 'contracts/fixtures/sdk-parity/v1', name), 'utf8'));
}

const wire = load('wire.json') as {
  signals: { request: Schemas['CurrentSignalsQuery']; response: CurrentSignalsResult };
  reports: { request: Schemas['CurrentReportsQuery']; response: Schemas['CurrentReportsResult'] };
};
const cases = load('cases.json') as { typedReads: TypedRead[] };
// The fixture is the provider catalog; a manifest adds the gateway's own fields.
const manifest = validateCatalog({
  apiVersion: '1.0',
  adapterInstanceId: 'adapter-1',
  ...(load('catalog.json') as object),
});

describe('shared SDK parity fixtures', () => {
  it('reads current signals and reaches every typed read outcome', async () => {
    const fetch = new FakeFetch().respond(
      byPath({ 'current/signals/query': json(wire.signals.response), catalog: json(manifest) }),
    );
    const client = new CommunicationClient({ baseUrl: 'http://gateway.test', fetch: fetch.fetch });

    const result = await client.queryCurrentSignals(wire.signals.request.streams);

    expect(result).toEqual(wire.signals.response);
    expect(client.unverifiedObservations).toBe(0);
    for (const read of cases.typedReads) {
      const state = found(result.items.find((s) => s.entityId === read.entityId && s.signalId === read.signalId));
      const descriptor = found(manifest.signals.find((s) => s.id === read.signalId));
      const version = found(manifest.reports.find((r) => r.id === descriptor.reportId)).schemaVersion;
      const latest = state.latest && observationValue(state.latest);
      const outcome =
        read.requestedType !== descriptor.valueType
          ? 'typeMismatch'
          : read.schemaVersion !== version
            ? 'schemaMismatch'
            : !latest
              ? 'unavailable'
              : latest.kind === 'present'
                ? 'value'
                : latest.kind;
      expect(outcome, read.name).toBe(read.outcome);
      if (latest?.kind === 'present' && outcome === 'value') expect(latest.value, read.name).toBe(read.value);
      if (outcome === 'null' || outcome === 'absent') {
        expect(state.lastValid && observationValue(state.lastValid), read.name).toEqual({
          kind: 'present',
          value: read.lastValid,
        });
      }
    }
    await client.dispose();
  });

  it('reads the current reports wire with exact strings, null, absence and unavailable state', () => {
    const { request, response } = wire.reports;
    const [known, unavailable] = response.items;

    expect(response.items.map(({ providerId, entityId, reportId }) => ({ providerId, entityId, reportId }))).toEqual(
      request.streams,
    );
    const latest = found(found(known).latest);
    expect(latest).toMatchObject({
      schemaVersion: 1,
      ingestionSequence: '2',
      sourceTimestamp: '2026-01-01T10:00:01.0000000Z',
    });
    const data = latest.data as Record<string, unknown>;
    expect(data['counter']).toBe('9223372036854775807');
    expect(data['total']).toBe('18446744073709551615');
    expect(data['amount']).toBe('123456789012345678901234.000000000000000001');
    expect(data['ratio']).toBeNull();
    expect('note' in data).toBe(false);
    expect(unavailable).not.toHaveProperty('latest');
  });

  it('reads the versioned schema the report descriptor names', () => {
    const report = found(manifest.reports[0]);
    const schemas: readonly Schemas['SchemaDescriptor'][] = (
      load('catalog.json') as { schemas: Schemas['SchemaDescriptor'][] }
    ).schemas;

    const schema = schemas.find((s) => s.schemaId === report.schemaId && s.version === report.schemaVersion);

    expect(schema?.schema).toMatchObject({
      $schema: 'https://json-schema.org/draft/2020-12/schema',
      required: ['counter', 'total', 'amount', 'ratio', 'moment'],
    });
  });
});
