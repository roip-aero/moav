import type { CatalogManifest, OriginHealth } from '@moav/client';
import { describe, expect, it } from 'vitest';
import {
  buildInput,
  defaultValues,
  degradedMessage,
  latestHealth,
  parseFields,
  simulationControls,
  sourceState,
} from '../../../src/features/sources/model';
import { CATALOG } from '../../catalog-fixture';
import { operation } from './operations';

const health = (connectivity: string, activity: string, reasonCode?: string): OriginHealth => ({
  providerId: 'p.one',
  connectivity,
  activity,
  ...(reasonCode ? { reasonCode } : {}),
  changedAt: '2026-01-01T00:00:00Z',
});

describe('source state', () => {
  it('keeps intentional pause, silence and interruption apart', () => {
    const paused = sourceState(health('connected', 'paused', 'paused'));
    const silent = sourceState(health('connected', 'silent', 'silent'));
    const interrupted = sourceState(health('reconnecting', 'unavailable', 'interrupted'));
    expect([paused.kind, silent.kind, interrupted.kind]).toEqual(['paused', 'silent', 'interrupted']);
    expect(paused.health).toBe('healthy');
    expect(paused.label).toContain('intentional');
    expect(silent.health).toBe('degraded');
    expect(silent.label).toContain('unexpected');
    expect(interrupted.health).toBe('unavailable');
  });

  it('covers active, faulted and unknown', () => {
    expect(sourceState(health('connected', 'active')).kind).toBe('active');
    expect(sourceState(health('faulted', 'unavailable')).kind).toBe('faulted');
    expect(sourceState(undefined).kind).toBe('unknown');
  });

  it('takes the newer of the pushed and the polled health, preferring the pushed one', () => {
    const older = health('connected', 'active');
    const newer = { ...health('connected', 'paused'), changedAt: '2026-01-01T00:00:01Z' };
    expect(latestHealth(older, newer)).toBe(newer);
    expect(latestHealth(newer, older)).toBe(newer);
    const same = { ...older };
    expect(latestHealth(older, same)).toBe(older);
    expect(latestHealth(undefined, older)).toBe(older);
  });

  it('names only the affected sources in the degraded message', () => {
    const sources = [
      { name: 'One', state: sourceState(health('connected', 'active')) },
      { name: 'Two', state: sourceState(health('reconnecting', 'unavailable', 'interrupted')) },
      { name: 'Three', state: sourceState(health('connected', 'paused')) },
    ];
    const message = degradedMessage(sources);
    expect(message).toContain('Two');
    expect(message).not.toContain('One');
    expect(message).not.toContain('Three');
    expect(degradedMessage(sources.filter((s) => s.name !== 'Two'))).toBeNull();
  });
});

describe('simulation controls', () => {
  const catalog: CatalogManifest = {
    ...CATALOG,
    operations: [
      operation('p.one', 'one.stats', 'simulation.statistics'),
      operation('p.one', 'one.pause', 'simulation.pause'),
      operation('p.one', 'one.other', 'sampleGeneration'),
      operation('p.one', 'one.unknown', 'simulation.teleport'),
    ],
  };

  it('come only from declared simulation capabilities of that source, in a fixed order', () => {
    expect(simulationControls(catalog, 'p.one').map((c) => [c.kind, c.operation.id])).toEqual([
      ['pause', 'one.pause'],
      ['statistics', 'one.stats'],
    ]);
    expect(simulationControls(catalog, 'p.two')).toEqual([]);
    expect(simulationControls(CATALOG, 'p.one')).toEqual([]);
  });
});

function parsed(schema: unknown) {
  const fields = parseFields(schema);
  if (!fields) throw new Error('The schema was not accepted.');
  return fields;
}

describe('input fields', () => {
  const object = (properties: object, required = Object.keys(properties)) => ({
    type: 'object',
    additionalProperties: false,
    required,
    properties,
  });

  it('take member names, bounds and choices from the schema', () => {
    expect(parseFields(object({ multiplier: { type: 'number', minimum: 0.1, maximum: 100 } }))).toEqual([
      { name: 'multiplier', kind: 'number', required: true, minimum: 0.1, maximum: 100 },
    ]);
    expect(parseFields(object({ scenario: { type: 'string', enum: ['calm', 'rough'] } }))).toEqual([
      { name: 'scenario', kind: 'string', required: true, choices: ['calm', 'rough'] },
    ]);
    expect(parseFields({ type: 'object', additionalProperties: false })).toEqual([]);
  });

  it('refuse what cannot be edited generically', () => {
    expect(parseFields({ type: 'null' })).toBeNull();
    expect(parseFields(object({ nested: { type: 'object' } }))).toBeNull();
    expect(parseFields(object({ nested: { type: 'object' } }, []))).toEqual([]);
    expect(parseFields(undefined)).toBeNull();
  });

  it('build typed input under the schema member names', () => {
    const fields = parsed(object({ count: { type: 'integer', minimum: 1, maximum: 5 }, flag: { type: 'boolean' } }));
    expect(defaultValues(fields)).toEqual({ count: '1', flag: false });
    expect(buildInput(fields, { count: '3', flag: true })).toEqual({ input: { count: 3, flag: true } });
    expect(buildInput(fields, { count: '9', flag: true })).toEqual({ error: expect.stringContaining('count') });
    expect(buildInput(fields, { count: '1.5', flag: true })).toEqual({ error: expect.stringContaining('count') });
    expect(buildInput(fields, { count: '', flag: true })).toEqual({ error: expect.stringContaining('count') });
  });

  it('require an explicit choice', () => {
    const fields = parsed(object({ scenario: { type: 'string', enum: ['calm'] } }));
    expect(defaultValues(fields)).toEqual({ scenario: '' });
    expect(buildInput(fields, { scenario: '' })).toEqual({ error: expect.stringContaining('scenario') });
    expect(buildInput(fields, { scenario: 'calm' })).toEqual({ input: { scenario: 'calm' } });
  });
});
