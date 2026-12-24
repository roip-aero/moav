import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { CommunicationClient, MoavProtocolError } from '../src/index.js';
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

test('raw history preserves explicit streams, UTC clocks and exact wire values', async () => {
  const fixture: unknown = JSON.parse(
    readFileSync(new URL('../../../contracts/fixtures/history-api/raw.json', import.meta.url), 'utf8'),
  );
  const response: unknown = JSON.parse(
    readFileSync(new URL('../../../contracts/fixtures/history-api/response.json', import.meta.url), 'utf8'),
  );
  checkFixture(fixture, response);
  let body = response;
  const client = new CommunicationClient({ baseUrl: 'http://test', fetch: async () => Response.json(body) });
  expect(await client.history.signals(fixture.query)).toEqual(response);
  body = { ...(response as object), hasMore: true };
  await expect(client.history.signals(fixture.query)).rejects.toBeInstanceOf(MoavProtocolError);
  await client.dispose();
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

test('paginates exact numeric buckets with original quality and fractional clocks', async () => {
  const data = JSON.parse(
    readFileSync(new URL('../../../contracts/fixtures/history-api/response.json', import.meta.url), 'utf8'),
  ) as Schemas['HistoryResultOfSignalKeyAndSignalObservation'];
  const precision = JSON.parse(
    readFileSync(new URL('../../../contracts/fixtures/history-aggregation/precision.json', import.meta.url), 'utf8'),
  ) as string[][];
  const series = data.items[0],
    sample = series?.items[0];
  if (!series || !sample) throw Error();
  const from = '1970-01-01T00:00:02.0000001Z',
    to = '1970-01-01T00:00:08.0000001Z';
  const query = { streams: [series.stream], from, to, mode: 'numericBuckets', bucketWidthMs: 1000, limit: 1 } as const;
  const qualityCounts = {
    present: 2,
    absent: 0,
    null: 0,
    valid: 2,
    unknown: 0,
    invalid: 0,
    duplicate: 0,
    outOfOrder: 0,
    sourceTimeUnavailable: 0,
    outsideExpectedRange: 1,
  };
  let i = 0;
  const client = new CommunicationClient({
    baseUrl: 'http://test',
    fetch: async (_, init) => {
      const [, low, high, average] = precision[i] ?? [];
      expect(JSON.parse(String(init.body)).cursor).toBe(i ? String(i) : undefined);
      const clock = (n: number) => from.replace('02.', String(2 + n).padStart(2, '0') + '.');
      const item = (value: unknown) => ({
        ...sample,
        timestamp: clock(i),
        observation: { ...sample.observation, value, effectiveTimestamp: clock(i), sourceTimestamp: clock(i) },
      });
      const first = item(low),
        last = item(high);
      const bucket = {
        from: clock(i),
        to: clock(i + 1),
        first,
        last,
        minimum: first,
        maximum: last,
        totalCount: 2,
        validCount: 2,
        qualityCounts,
        average,
      };
      const hasMore = ++i < precision.length;
      return Response.json({
        ...data,
        items: [{ stream: series.stream, items: [], buckets: [bucket] }],
        hasMore,
        ...(hasMore ? { nextCursor: String(i) } : {}),
      });
    },
  });
  const averages = [];
  for await (const page of client.history.signalPages(query)) {
    const b = page.items[0]?.buckets?.[0];
    expect(b?.qualityCounts).toEqual(qualityCounts);
    expect(b?.first?.timestamp).toMatch(/\.0000001Z$/);
    averages.push(b?.average);
  }
  expect(averages).toEqual(precision.map((row) => row[3]));
  await client.dispose();
});
