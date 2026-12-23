import { readFileSync } from 'node:fs';
import { it, expect } from 'vitest';
import { CommunicationClient, observationValue, validateSignalObservation, valuePresence } from '../src/index.js';
import { FakeFetch, json } from './helpers/fakes.js';

function fixture(path: string): unknown {
  return JSON.parse(readFileSync(new URL('../../../contracts/fixtures/' + path + '.json', import.meta.url), 'utf8'));
}

it('distinguishes arrival flags from current freshness throughout the quality timeline', async () => {
  const { providerId, entityId, signalId, steps } = fixture('quality/timeline') as {
    providerId: string;
    entityId: string;
    signalId: string;
    steps: {
      at: string;
      admit?: { data: { f64?: number | null } };
      signalFlags?: string;
      expected: { signal: number | null; lastValid: number | null; availability: string | null; freshness: string };
    }[];
  };
  const { catalog, arrivals, snapshots } = fixture('value-semantics/quality') as {
    catalog: unknown;
    arrivals: unknown[];
    snapshots: { latest: number | null; lastValid: number | null; freshness: string }[];
  };
  const stream = { providerId, entityId, signalId };
  const arrival = (sequence: number | null) => (sequence === null ? undefined : arrivals[sequence - 1]);
  let response: unknown = catalog;
  const fake = new FakeFetch().respond((request) => json(response)(request));
  const client = new CommunicationClient({ baseUrl: 'http://gateway.test/', fetch: fake.fetch });
  let index = 0;
  try {
    await client.getCatalog();
    expect(snapshots).toHaveLength(steps.length);
    for (const [i, { at, admit, signalFlags, expected }] of steps.entries()) {
      if (admit) {
        const observation = validateSignalObservation(arrivals[index++]);
        expect(observation).toMatchObject({ ...stream, receivedTimestamp: at, validity: 'valid' });
        expect(observation.flags.map((flag) => flag.charAt(0).toUpperCase() + flag.slice(1)).join(', ') || 'None').toBe(
          signalFlags,
        );
        expect(observation.value).toBe(admit.data.f64);
        expect(valuePresence(observation)).toBe(observation.availability);
      }
      const snapshot = snapshots[i];
      if (!snapshot) throw new Error('Missing timeline snapshot');
      const item = {
        ...stream,
        evaluatedAt: at,
        freshness: snapshot.freshness,
        latest: arrival(snapshot.latest),
        lastValid: arrival(snapshot.lastValid),
      };
      response = { gatewaySessionId: 'session', catalogRevision: 'lab-r2', items: [item] };
      const [state] = (await client.queryCurrentSignals([stream])).items;
      if (!state) throw new Error('Missing timeline state');
      expect(state.latest?.ingestionSequence).toBe(expected.signal?.toString());
      expect(state.lastValid?.ingestionSequence).toBe(expected.lastValid?.toString());
      expect(state.freshness).toBe(expected.freshness.charAt(0).toLowerCase() + expected.freshness.slice(1));
      expect(state.latest?.availability ?? null).toBe(expected.availability?.toLowerCase() ?? null);
    }
  } finally {
    await client.dispose();
  }
  expect(index).toBe(arrivals.length);
});

it('reads provider-scoped siblings, fixed indices and distinct present false and zero', async () => {
  const { catalog, current } = fixture('value-semantics/structured') as { catalog: unknown; current: unknown };
  const fake = new FakeFetch().respond(json(catalog), json(current));
  const client = new CommunicationClient({ baseUrl: 'http://gateway.test/', fetch: fake.fetch });
  try {
    const manifest = await client.getCatalog();
    expect(manifest.signals.map((d) => d.valuePath)).toEqual(['/samples', '/samples/1/n', '/ready', '/zero']);
    const streams = ['sky.samples', 'sky.second', 'sky.ready', 'sky.zero'].map((signalId) => ({
      providerId: 'lab.sky',
      signalId,
    }));
    const result = await client.queryCurrentSignals(streams);
    expect(fake.requests[1]?.body).toStrictEqual({ streams });
    expect(result.catalogRevision).toBe('lab-r2');
    const observations = result.items.map((state, i) => {
      expect(state.freshness).toBe('unknown');
      expect(state).not.toHaveProperty('entityId');
      expect(state.latest).not.toHaveProperty('entityId');
      expect(state.latest).toMatchObject({
        ...streams[i],
        catalogRevision: manifest.revision,
        reportId: 'sky.report',
        observationRef: 'parent-42',
        availability: 'present',
      });
      if (!state.latest) throw new Error('Missing latest observation');
      return state.latest;
    });
    expect(observations.map(observationValue)).toStrictEqual(
      [[{ n: 3 }, { n: 7 }], 7, false, 0].map((value) => ({ kind: 'present', value })),
    );
    expect(observations.map((o) => o.validity)).toEqual(['valid', 'valid', 'unknown', 'invalid']);
    expect(observations[3]?.flags).toEqual(['outsideExpectedRange', 'sourceTimeUnavailable']);
  } finally {
    await client.dispose();
  }
});
