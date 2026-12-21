import type { CatalogManifest, SignalDescriptor, SignalObservation, StreamKey } from '@moav/client';

/** Invented catalog for unit tests: two sources, one with entity-scoped reports and one without entities. */
export function signal(
  providerId: string,
  id: string,
  valueType: SignalDescriptor['valueType'],
  extra: Partial<SignalDescriptor> = {},
): SignalDescriptor {
  return {
    providerId,
    id,
    reportId: `${providerId}.report`,
    valuePath: `/${id}`,
    valueType,
    displayName: `Signal ${id}`,
    categoryPath: [],
    tags: [],
    ...extra,
  };
}

export const CATALOG: CatalogManifest = {
  apiVersion: '1.0',
  revision: 'test-r1',
  adapterInstanceId: 'adapter-1',
  sources: [
    { providerId: 'p.one', displayName: 'Source one', revision: 'r1', capabilities: [] },
    { providerId: 'p.two', displayName: 'Source two', revision: 'r1', capabilities: [] },
  ],
  entities: [
    { providerId: 'p.one', id: 'e1', displayName: 'Entity one' },
    { providerId: 'p.one', id: 'e2', displayName: 'Entity two' },
  ],
  reports: [
    {
      providerId: 'p.one',
      id: 'p.one.report',
      displayName: 'Report one',
      schemaId: 's1',
      schemaVersion: 1,
      entityScoped: true,
      categoryPath: [],
      tags: [],
    },
    {
      providerId: 'p.two',
      id: 'p.two.report',
      displayName: 'Report two',
      schemaId: 's2',
      schemaVersion: 1,
      entityScoped: false,
      categoryPath: [],
      tags: [],
    },
  ],
  signals: [
    signal('p.one', 'depth', 'int32', { displayName: 'Depth', unit: 'm' }),
    signal('p.one', 'ratio', 'float64', { displayName: 'Ratio' }),
    signal('p.one', 'counter', 'uint64', { displayName: 'Counter', unit: 'events' }),
    signal('p.one', 'mode', 'enum', { displayName: 'Mode', enumValues: ['a', 'b'] }),
    signal('p.one', 'ok', 'boolean', { displayName: 'OK' }),
    signal('p.one', 'small', 'float32', { displayName: 'Small' }),
    signal('p.one', 'price', 'decimal', { displayName: 'Price', unit: 'credits' }),
    signal('p.one', 'label', 'string', { displayName: 'Label' }),
    signal('p.two', 'speed', 'float64', { displayName: 'Speed', unit: 'm/s' }),
  ],
};

export function observation(
  key: StreamKey,
  sequence: string,
  extra: Partial<SignalObservation> = {},
): SignalObservation {
  return {
    ...key,
    reportId: `${key.providerId}.report`,
    observationRef: `ref-${sequence}`,
    catalogRevision: 'test-r1',
    gatewaySessionId: 'session-1',
    ingestionSequence: sequence,
    sourceTimestamp: `2026-01-01T00:00:0${sequence.slice(-1)}.1234567Z`,
    receivedTimestamp: `2026-01-01T00:00:0${sequence.slice(-1)}.2345678Z`,
    effectiveTimestamp: `2026-01-01T00:00:0${sequence.slice(-1)}.1234567Z`,
    value: Number(sequence),
    availability: 'present',
    validity: 'valid',
    flags: [],
    ...extra,
  };
}
