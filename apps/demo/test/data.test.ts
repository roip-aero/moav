import { describe, expect, it } from 'vitest';
import { MAX_DATA_ROWS, dataRows } from '../src/data';

const lines = (value: unknown): string[] =>
  dataRows(value).map((r) => `${'  '.repeat(r.depth)}${r.label}${r.text === null ? '' : `: ${r.text}`}`);

describe('data rows', () => {
  it('lists nested fields under their heading', () => {
    expect(lines({ level: 3, readings: { x: 1.5, y: null }, on: false })).toEqual([
      'level: 3',
      'readings',
      '  x: 1.5',
      '  y: null',
      'on: false',
    ]);
  });

  it('keeps short lists on one line and numbers the items of the others', () => {
    expect(lines({ tags: ['a', 'b'], none: [], items: [{ name: 'views', value: 3 }] })).toEqual([
      'tags: a, b',
      'none: (empty list)',
      'items',
      '  1: name views, value 3',
    ]);
  });

  it('says what is empty and shows a bare value', () => {
    expect(lines({ note: '', nested: {} })).toEqual(['note: (empty text)', 'nested: (no fields)']);
    expect(lines(null)).toEqual(['Value: null']);
  });

  it('is bounded', () => {
    const wide = Object.fromEntries(Array.from({ length: 500 }, (_, i) => [`f${i}`, i]));
    expect(dataRows(wide)).toHaveLength(MAX_DATA_ROWS);
    expect(dataRows({ a: wide, b: wide })).toHaveLength(MAX_DATA_ROWS);
  });
});
