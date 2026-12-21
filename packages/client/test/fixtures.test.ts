import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import {
  booleanValue,
  hasFlag,
  hasValueKey,
  isAbsent,
  isCompatibleApiVersion,
  isExplicitNull,
  numberValue,
  observationValue,
  parseApiVersion,
  sameStream,
  streamKeyOf,
  streamKeyToString,
  stringValue,
  valuePresence,
} from '../src/index.js';
import type {
  Availability,
  CatalogManifest,
  CurrentSignalState,
  ObservationFlag,
  SignalBatch,
  SignalObservation,
  StreamKey,
} from '../src/index.js';

const fixtureDir = new URL('../../../contracts/fixtures/a-overview/', import.meta.url);
const readFixture = (path: string): string => readFileSync(new URL(path, fixtureDir), 'utf8');

/** The provider catalog fixture is the gateway manifest without gateway-assigned fields. */
type ProviderCatalog = Pick<CatalogManifest, 'revision' | 'sources' | 'entities' | 'reports' | 'signals' | 'schemas'>;

interface Extraction {
  readonly signalId: string;
  readonly availability: Availability;
  readonly value?: unknown;
  readonly flags?: ObservationFlag[];
}

interface Extractions {
  readonly valid: Record<string, Extraction[]>;
  readonly invalid: string[];
  readonly streams: StreamKey[];
}

const catalog = JSON.parse(readFixture('catalog.json')) as ProviderCatalog;
const extractions = JSON.parse(readFixture('expected/extractions.json')) as Extractions;

/** Builds a wire observation from a fixture extraction the way the gateway serializes it (absent → no value key). */
function toWireJson(extraction: Extraction, sequence: string): string {
  const wire: Record<string, unknown> = {
    providerId: 'p',
    entityId: 'e',
    signalId: extraction.signalId,
    reportId: 'r',
    observationRef: 'ref',
    catalogRevision: catalog.revision,
    gatewaySessionId: 's',
    ingestionSequence: sequence,
    receivedTimestamp: '2026-01-01T10:00:00.1234567Z',
    effectiveTimestamp: '2026-01-01T10:00:00.1234567Z',
  };
  if ('value' in extraction) {
    wire['value'] = extraction.value;
  }
  wire['availability'] = extraction.availability;
  wire['validity'] = 'valid';
  wire['flags'] = extraction.flags ?? [];
  return JSON.stringify(wire);
}

describe('a.overview fixture through SDK types', () => {
  it('parses the catalog: revision, entities and typed signal descriptors', () => {
    expect(catalog.revision).toBe('demo-a-r1');
    expect(catalog.sources.map((s) => s.providerId)).toHaveLength(1);
    expect(catalog.entities).toHaveLength(2);
    const types = catalog.signals.map((s) => s.valueType).sort();
    expect(types).toEqual(['boolean', 'enum', 'float64', 'int32']);
    const enumSignal = catalog.signals.find((s) => s.valueType === 'enum');
    expect(enumSignal?.enumValues?.length).toBeGreaterThan(0);
    const ranged = catalog.signals.find((s) => s.expectedRange !== undefined);
    expect(ranged?.expectedRange?.minimum).toBe(0);
    // Every signal belongs to a declared report.
    const reports = new Set(catalog.reports.map((r) => r.id));
    expect(catalog.signals.every((s) => reports.has(s.reportId))).toBe(true);
  });

  it('keeps explicit null and present values apart with the presence helpers', () => {
    let explicitNulls = 0;
    for (const [name, entries] of Object.entries(extractions.valid)) {
      for (const entry of entries) {
        const observation = JSON.parse(toWireJson(entry, '1')) as SignalObservation;
        expect(valuePresence(observation), `${name} ${entry.signalId}`).toBe(entry.availability);
        expect(valuePresence(observation)).toBe(observation.availability);
        if (entry.availability === 'null') {
          explicitNulls++;
          expect(hasValueKey(observation)).toBe(true);
          expect('value' in observation).toBe(true);
          expect(isExplicitNull(observation)).toBe(true);
          expect(isAbsent(observation)).toBe(false);
          expect(observationValue(observation)).toEqual({ kind: 'null', value: null });
          expect(numberValue(observation)).toBeUndefined();
        } else {
          expect(observationValue(observation)).toEqual({ kind: 'present', value: entry.value });
        }
      }
    }
    expect(explicitNulls).toBeGreaterThan(0);
  });

  it('distinguishes an absent value (no key) from explicit null', () => {
    const absent = JSON.parse(
      toWireJson({ signalId: 'a.reading-x', availability: 'absent' }, '2'),
    ) as SignalObservation;
    expect('value' in absent).toBe(false);
    expect(isAbsent(absent)).toBe(true);
    expect(isExplicitNull(absent)).toBe(false);
    expect(valuePresence(absent)).toBe('absent');
    expect(observationValue(absent)).toEqual({ kind: 'absent' });
    // A JS object with value: undefined is not on the wire; JSON round trip drops the key exactly like the gateway.
    expect(JSON.stringify(absent)).not.toContain('"value"');
  });

  it('exposes typed accessors for numeric, boolean and enum values', () => {
    const entries = extractions.valid['valid-unit-a-1'] ?? [];
    const bySignal = new Map(entries.map((e) => [e.signalId, JSON.parse(toWireJson(e, '3')) as SignalObservation]));
    const numeric = catalog.signals.filter((s) => s.valueType === 'int32' || s.valueType === 'float64');
    for (const descriptor of numeric) {
      const observation = bySignal.get(descriptor.id);
      expect(observation && numberValue(observation)).toBeTypeOf('number');
    }
    const boolean = catalog.signals.find((s) => s.valueType === 'boolean');
    const enumeration = catalog.signals.find((s) => s.valueType === 'enum');
    const booleanObs = boolean && bySignal.get(boolean.id);
    const enumObs = enumeration && bySignal.get(enumeration.id);
    expect(booleanObs && booleanValue(booleanObs)).toBeTypeOf('boolean');
    expect(enumObs && enumeration.enumValues).toContain(enumObs && stringValue(enumObs));
  });

  it('reads flags as string arrays', () => {
    const entries = extractions.valid['valid-unit-a-no-source-time'] ?? [];
    expect(entries.length).toBeGreaterThan(0);
    for (const entry of entries) {
      const observation = JSON.parse(toWireJson(entry, '4')) as SignalObservation;
      expect(Array.isArray(observation.flags)).toBe(true);
      expect(hasFlag(observation, 'sourceTimeUnavailable')).toBe(true);
      expect(hasFlag(observation, 'duplicate')).toBe(false);
    }
  });

  it('uses signalId stream keys and ordinal identity', () => {
    expect(extractions.streams).toHaveLength(8);
    for (const key of extractions.streams) {
      expect(key.signalId).toBeTypeOf('string');
      expect(catalog.signals.some((s) => s.id === key.signalId && s.providerId === key.providerId)).toBe(true);
    }
    const first = extractions.streams[0] as StreamKey;
    expect(streamKeyToString(first)).toBe(`${first.providerId}/${first.entityId}/${first.signalId}`);
    expect(sameStream(first, { ...first })).toBe(true);
    expect(sameStream(first, { ...first, entityId: 'other' })).toBe(false);
    const keys = new Set(extractions.streams.map(streamKeyToString));
    expect(keys.size).toBe(8);
    const derived = streamKeyOf({ providerId: 'p', signalId: 's' });
    expect(derived).toEqual({ providerId: 'p', signalId: 's' });
    expect('entityId' in derived).toBe(false);
  });
});

describe('exact representations', () => {
  it('round-trips int64 strings beyond 2^53 and timestamps unchanged', () => {
    const text =
      '{"gatewaySessionId":"s","generation":"9007199254740993","subscriptionId":"x","subscriptionRevision":1,' +
      '"batchSequence":"18446744073709551615","observations":[{"providerId":"p","signalId":"s","reportId":"r",' +
      '"observationRef":"o","catalogRevision":"c","gatewaySessionId":"s","ingestionSequence":"9007199254740993",' +
      '"sourceTimestamp":"2026-01-01T10:00:00.1234567Z","receivedTimestamp":"2026-01-01T10:00:00.1000000Z",' +
      '"effectiveTimestamp":"2026-01-01T10:00:00.1234567Z","value":null,"availability":"null","validity":"valid",' +
      '"flags":["outOfOrder","duplicate"]}]}';
    const parsed = JSON.parse(text) as SignalBatch;
    const observation = parsed.observations[0] as SignalObservation;
    expect(observation.ingestionSequence).toBe('9007199254740993');
    expect(typeof observation.ingestionSequence).toBe('string');
    expect(BigInt(observation.ingestionSequence)).toBe(9007199254740993n);
    expect(parsed.batchSequence).toBe('18446744073709551615');
    expect(observation.sourceTimestamp).toBe('2026-01-01T10:00:00.1234567Z');
    expect(isExplicitNull(observation)).toBe(true);
    expect(JSON.stringify(parsed)).toBe(text);
  });

  it('keeps an omitted latest observation absent in current state', () => {
    const state = JSON.parse(
      '{"providerId":"p","signalId":"s","freshness":"neverReceived","evaluatedAt":"2026-01-01T10:00:00.0000000Z"}',
    ) as CurrentSignalState;
    expect(state.latest).toBeUndefined();
    expect(state.freshness).toBe('neverReceived');
  });

  it('checks API version compatibility by major', () => {
    expect(isCompatibleApiVersion('1.0')).toBe(true);
    expect(isCompatibleApiVersion('1.7')).toBe(true);
    expect(isCompatibleApiVersion('2.0')).toBe(false);
    expect(isCompatibleApiVersion('')).toBe(false);
    expect(isCompatibleApiVersion(undefined)).toBe(false);
    expect(parseApiVersion('1.12')).toEqual({ major: 1, minor: 12 });
    expect(parseApiVersion('x.1')).toBeUndefined();
  });
});
