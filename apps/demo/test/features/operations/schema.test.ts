import { describe, expect, it } from 'vitest';
import {
  eligibleEntities,
  isDefiniteRejection,
  parseTimeout,
  shownStatus,
  STATUS_LOOKS,
  targetProblem,
} from '../../../src/features/operations/model';
import {
  canonicalText,
  inputValidator,
  jsonText,
  parseInput,
  seedValue,
} from '../../../src/features/operations/schema';
import { MoavApiError, MoavConnectionError } from '@moav/client';
import type { CatalogManifest } from '@moav/client';
import { INPUT_SCHEMA, operation } from './fake-client';

describe('input schema', () => {
  it('seeds required members and defaults', () => {
    expect(seedValue(INPUT_SCHEMA)).toEqual({ amount: 1, label: 'x' });
    expect(seedValue({ type: 'object' })).toEqual({});
    expect(
      seedValue({
        type: 'object',
        required: ['list', 'kind', 'flag'],
        properties: { list: { type: 'array', minItems: 2, items: { $ref: '#/$defs/n' } }, kind: { enum: ['b', 'a'] } },
        $defs: { n: { type: 'number', minimum: 3 } },
      }),
    ).toEqual({ list: [3, 3], kind: 'b', flag: null });
  });

  it('lists every violation by path', () => {
    const validate = inputValidator(INPUT_SCHEMA);
    expect(validate({ amount: 1, label: 'x' })).toEqual([]);
    expect(validate({ amount: 20, label: 'too long', 'a/b': 1 })).toEqual([
      { path: '/amount', keyword: 'maximum' },
      { path: '/label', keyword: 'maxLength' },
      { path: '/a~1b', keyword: 'additionalProperties' },
    ]);
    expect(validate({})).toEqual([
      { path: '/amount', keyword: 'required' },
      { path: '/label', keyword: 'required' },
    ]);
    expect(validate(3)).toEqual([{ path: '', keyword: 'type' }]);
  });

  it('follows references and reports failures only the full check sees', () => {
    const validate = inputValidator({
      type: 'array',
      items: { $ref: '#/$defs/n' },
      not: { maxItems: 0 },
      $defs: { n: { type: 'integer' } },
    });
    expect(validate(['a', 'b'])).toEqual([
      { path: '/0', keyword: 'type' },
      { path: '/1', keyword: 'type' },
    ]);
    expect(validate([])).toEqual([{ path: '', keyword: 'not' }]);
  });

  it('keeps large numbers exact', () => {
    const parsed = parseInput('{"b":9007199254740993,"a":1}');
    if (parsed.error !== undefined) throw new Error(parsed.error);
    const value = (parsed as { value: unknown }).value;
    expect(jsonText(value, 0)).toBe('{"b":9007199254740993,"a":1}');
    expect(canonicalText(value)).toBe('{"a":1,"b":9007199254740993}');
    expect(parseInput('{').error).toBeDefined();
  });
});

describe('operation rules', () => {
  const catalog = {
    sources: [],
    entities: [
      { providerId: 'p.one', id: 'e1', displayName: 'One', entityType: 'thing' },
      { providerId: 'p.one', id: 'e2', displayName: 'Two', entityType: 'other' },
      { providerId: 'p.two', id: 'e3', displayName: 'Three', entityType: 'thing' },
    ],
  } as unknown as CatalogManifest;

  it('offers or requires a target by policy', () => {
    const required = operation({ target: { requirement: 'required', entityTypes: ['thing'] } });
    expect(eligibleEntities(required, catalog).map((e) => e.id)).toEqual(['e1']);
    expect(targetProblem(required, catalog, '')).toBeDefined();
    expect(targetProblem(required, catalog, 'e2')).toBeDefined();
    expect(targetProblem(required, catalog, 'e1')).toBeUndefined();
    const optional = operation({ target: { requirement: 'optional', entityTypes: [] } });
    expect(eligibleEntities(optional, catalog)).toHaveLength(2);
    expect(targetProblem(optional, catalog, '')).toBeUndefined();
    expect(eligibleEntities(operation(), catalog)).toEqual([]);
  });

  it('bounds timeoutMs by the descriptor', () => {
    expect(parseTimeout(operation(), '')).toEqual({ value: undefined });
    expect(parseTimeout(operation(), '100')).toEqual({ value: 100 });
    expect(parseTimeout(operation(), '5000')).toEqual({ value: 5000 });
    for (const text of ['99', '5001', '1.5', '1e3', 'x']) expect(parseTimeout(operation(), text).error).toBeDefined();
  });

  it('tells a rejection from an ambiguous failure', () => {
    for (const status of [400, 404, 409, 422, 429, 503])
      expect(isDefiniteRejection(new MoavApiError(status, undefined))).toBe(true);
    for (const status of [408, 500, 502, 504])
      expect(isDefiniteRejection(new MoavApiError(status, undefined))).toBe(false);
    expect(isDefiniteRejection(new MoavConnectionError('lost'))).toBe(false);
  });

  it('gives every shown status its own text and look', () => {
    const looks = Object.values(STATUS_LOOKS);
    expect(new Set(looks.map((l) => l.label)).size).toBe(looks.length);
    expect(new Set(looks.map((l) => l.glyph)).size).toBe(looks.length);
    expect(shownStatus('failed', 'PROVIDER_OUTPUT_INVALID')).toBe('invalidOutput');
    expect(shownStatus('failed', 'PROVIDER_FAILURE')).toBe('failed');
  });
});
