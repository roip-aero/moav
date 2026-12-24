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

import { KEY, observation } from './helpers/fakes.js';

test.each([1, 2])('counts predecessors against a global limit of %i for signals and reports', async (limit) => {
  const data = JSON.parse(
    readFileSync(new URL('../../../contracts/fixtures/history-api/response.json', import.meta.url), 'utf8'),
  ) as Schemas['HistoryResultOfSignalKeyAndSignalObservation'];
  for (const reports of [false, true]) {
    const signals = [KEY, { ...KEY, entityId: 'second' }];
    const parents = signals.map(({ providerId, entityId }) => ({ providerId, entityId, reportId: 'test.report' }));
    let offset = 0;
    const client = new CommunicationClient({
      baseUrl: 'http://test',
      fetch: async () => {
        const start = offset;
        offset += limit;
        const items = (reports ? parents : signals).map((stream, i) => {
          function sample(n: number) {
            const timestamp = n < 2 ? '2026-01-01T09:59:59Z' : '2026-01-01T10:00:00Z';
            const obs = { ...observation(n + 1), ...stream, sourceTimestamp: timestamp, effectiveTimestamp: timestamp };
            return {
              timestamp,
              usedReceiptFallback: false,
              position: { lineage: 'example', token: String(n + 1) },
              observation: reports ? { ...obs, signalId: undefined, schemaVersion: 1, data: {} } : obs,
            };
          }
          return {
            stream,
            ...(start <= i && i < offset ? { previous: sample(i) } : {}),
            items: start <= 2 + i && 2 + i < offset ? [sample(2 + i)] : [],
          };
        });
        return Response.json({
          ...data,
          items,
          hasMore: offset < 4,
          ...(offset < 4 ? { nextCursor: String(offset) } : {}),
        });
      },
    });
    const q = { limit, includePrevious: true, from: '2026-01-01T10:00:00Z', to: '2026-01-01T10:00:01Z' };
    const pages = reports
      ? client.history.reportPages({ ...q, streams: parents })
      : client.history.signalPages({ ...q, streams: signals });
    const refs = [];
    for await (const page of pages)
      for (const series of page.items) {
        if (series.previous) refs.push(series.previous.observation.observationRef);
        refs.push(...series.items.map((x) => x.observation.observationRef));
      }
    expect(refs).toEqual(['ref-1', 'ref-2', 'ref-3', 'ref-4']);
    if (limit === 2 && !reports) {
      offset = 0;
      await expect(client.history.signals({ ...q, streams: signals, limit: 1 })).rejects.toBeInstanceOf(
        MoavProtocolError,
      );
    }
    await client.dispose();
  }
});
