import { readFileSync } from 'node:fs';
import { expect, test } from 'vitest';
import type { components, paths } from '../src/generated/rest.js';

type Schemas = components['schemas'];
type RawQuery = paths['/api/v1/history/signals/query']['post']['requestBody']['content']['application/json'];
type Item = Schemas['HistoryResultOfSignalKeyAndSignalObservation']['items'][number]['items'][number];

test('raw history preserves explicit streams, UTC clocks and exact wire values', () => {
  const fixture = JSON.parse(
    readFileSync(new URL('../../../contracts/fixtures/history-api/raw.json', import.meta.url), 'utf8'),
  ) as { query: RawQuery; first: Item; maximum: number };
  const { streams, from, to } = fixture.query;
  const query: RawQuery = { streams, from, to, includePrevious: true };
  expect(query).toEqual(fixture.query);
  expect(streams.map(({ providerId, entityId }) => [providerId, entityId])).toEqual([
    ['test.one', 'a'],
    ['test.one', 'b'],
    ['test.two', 'a'],
  ]);
  const { observation, position, timestamp } = fixture.first;
  expect(timestamp).toBe(observation.sourceTimestamp);
  expect(Date.parse(timestamp)).toBe(Date.parse(from));
  expect(observation.value).toBe('18446744073709551615');
  expect(observation.ingestionSequence).toBe('1');
  expect(observation.catalogRevision).toBe('r1');
  expect(fixture.maximum).toBe(10000);
  const recovery: Schemas['RecoveryQuery'] = { after: position };
  expect(recovery.after).toEqual({ lineage: 'example', token: '1' });
});
