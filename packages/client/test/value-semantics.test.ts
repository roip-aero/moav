import { readFileSync } from 'node:fs';
import { expect, it } from 'vitest';
import { CommunicationClient, MoavProtocolError, isLosslessNumber } from '../src/index.js';
import { FakeFetch } from './helpers/fakes.js';

const read = (name: string) =>
  readFileSync(new URL('../../../contracts/fixtures/value-semantics/' + name + '.json', import.meta.url), 'utf8');
const rows = JSON.parse(read('values')) as { valueType: string; accept: string[]; reject: string[] }[];
const stream = { providerId: 'lab.sky', entityId: 'orb-1', signalId: 'sky.sample' };
const response = (body: string) => () => new Response(body, { headers: { 'Content-Type': 'application/json' } });

for (const { valueType, accept, reject } of rows) {
  for (const token of [...accept, ...reject]) {
    it(valueType + ' ' + token, async () => {
      const descriptor = valueType === 'enum' ? '"enum","enumValues":["blue","green"]' : JSON.stringify(valueType);
      const fake = new FakeFetch().respond(
        response(read('catalog').replace('"$type"', descriptor)),
        response(read('current').replace('"$token"', () => token)),
      );
      const client = new CommunicationClient({ baseUrl: 'http://gateway.test/', fetch: fake.fetch });
      try {
        const catalog = await client.getCatalog();
        expect(catalog.signals[0]?.valueType).toBe(valueType);
        const query = client.queryCurrentSignals([stream]);
        if (reject.includes(token)) {
          await expect(query).rejects.toThrow(MoavProtocolError);
          return;
        }
        const result = await query;
        expect(fake.requests[1]?.body).toStrictEqual({ streams: [stream] });
        const latest = result.items[0]?.latest;
        expect(latest).toMatchObject({
          ...stream,
          reportId: 'sky.report',
          observationRef: 'parent-42',
          catalogRevision: catalog.revision,
          ingestionSequence: '9007199254740993',
          receivedTimestamp: '2028-02-29T12:00:00.1000001Z',
        });
        const value = latest?.value;
        if (isLosslessNumber(value)) expect(value.value).toBe(token);
        else expect(value).toStrictEqual(JSON.parse(token));
      } finally {
        await client.dispose();
      }
    });
  }
}
