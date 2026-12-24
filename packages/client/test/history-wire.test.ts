import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import ts from 'typescript';
import { expect, test } from 'vitest';
import type { components, paths } from '../src/generated/rest.js';

type Schemas = components['schemas'];
type RawQuery = paths['/api/v1/history/signals/query']['post']['requestBody']['content']['application/json'];
type Item = Schemas['HistoryResultOfSignalKeyAndSignalObservation']['items'][number]['items'][number];

type Fixture = {
  query: RawQuery;
  first: Item;
  maximum: number;
  source: string[];
  received: string[];
  effective: string[];
};

function checkFixture(raw: unknown, response: unknown): asserts raw is Fixture {
  // Compile JSON literals in memory so enum literals, missing fields and excess
  // properties are checked against the generated endpoint, including the envelope.
  const path = fileURLToPath(new URL('./wire-fixture.ts', import.meta.url));
  const source = `
    import type { paths } from '../src/generated/rest.js';
    type Post = paths['/api/v1/history/signals/query']['post'];
    type Result = Post['responses'][200]['content']['application/json'];
    const response: Result = ${JSON.stringify(response)};
    const fixture: {
      query: Post['requestBody']['content']['application/json'];
      first: Result['items'][number]['items'][number];
      maximum: number; source: string[]; received: string[]; effective: string[];
    } = ${JSON.stringify(raw)};
  `;
  const options = {
    strict: true,
    skipLibCheck: true,
    types: [],
    module: ts.ModuleKind.NodeNext,
    target: ts.ScriptTarget.ES2022,
  };
  const host = ts.createCompilerHost(options);
  const read = host.readFile;
  host.readFile = (name) => (name.replaceAll('\\', '/') === path.replaceAll('\\', '/') ? source : read(name));
  const program = ts.createProgram([path], options, host);
  expect(ts.getPreEmitDiagnostics(program).map((d) => d.messageText)).toEqual([]);
}

test('raw history preserves explicit streams, UTC clocks and exact wire values', () => {
  const fixture: unknown = JSON.parse(
    readFileSync(new URL('../../../contracts/fixtures/history-api/raw.json', import.meta.url), 'utf8'),
  );
  const response: unknown = JSON.parse(
    readFileSync(new URL('../../../contracts/fixtures/history-api/response.json', import.meta.url), 'utf8'),
  );
  checkFixture(fixture, response);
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
