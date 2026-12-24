// The shared bounded historical recovery scenario (contracts/fixtures/sdk-parity/v1/cases.json).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { expect, it, vi } from 'vitest';
import { CommunicationClient, observationValue } from '../src/index.js';
import type { SignalObservation } from '../src/index.js';
import { ack, byPath, FakeFetch, hubFactory, json, systemInfo } from './helpers/fakes.js';
import { repoRoot } from './helpers/gateway.js';

interface Report {
  observationId: string;
  sourceTimestamp: string;
  data: Record<string, unknown>;
}
interface Expected {
  signalId: string;
  availability: string;
  value?: unknown;
  lastValid: unknown;
  sourceTimestamp: string;
}
function load(name: string): unknown {
  return JSON.parse(readFileSync(join(repoRoot, 'contracts/fixtures/sdk-parity/v1', name), 'utf8'));
}
const { recovery } = load('cases.json') as {
  recovery: { pageLimit: number; missed: Report[]; beyondBound: Report; expectedSnapshot: Expected[] };
};
const catalog = load('catalog.json') as { revision: string; signals: { id: string; valuePath: string }[] };

const identity = { providerId: 'demo.parity', entityId: 'rig-1' };
const position = (n: number) => ({ lineage: 'store', token: String(n) });

/** The occurrences the gateway records for the fixture reports, in admission order. */
function occurrences() {
  const seen = new Set<string>();
  return [...recovery.missed, recovery.beyondBound].map((report, i) => {
    const flags = seen.has(report.observationId) ? ['duplicate'] : [];
    seen.add(report.observationId);
    const common = {
      ...identity,
      reportId: 'parity.packet',
      observationRef: `occ-${i + 3}`,
      catalogRevision: catalog.revision,
      gatewaySessionId: 'session-1',
      ingestionSequence: String(i + 3),
      sourceTimestamp: report.sourceTimestamp.replace('Z', '.0000000Z'),
      receivedTimestamp: new Date().toISOString(),
      validity: 'valid',
      flags,
    };
    const signals = catalog.signals.map((signal) => {
      const field = signal.valuePath.slice(1);
      const value = report.data[field];
      return {
        ...common,
        signalId: signal.id,
        effectiveTimestamp: common.sourceTimestamp,
        availability: field in report.data ? (value === null ? 'null' : 'present') : 'absent',
        ...(field in report.data ? { value } : {}),
      } as SignalObservation;
    });
    return { position: position(i + 1), report: { ...common, schemaVersion: 1, data: report.data }, signals };
  });
}

it('recovers the bounded range and matches the shared expected state', async () => {
  const history = occurrences();
  const bound = recovery.missed.length;
  const fake = new FakeFetch().respond(
    byPath({
      'system/info': json({ ...systemInfo(), catalogRevision: catalog.revision }),
      catalog: json({ apiVersion: '1.0', adapterInstanceId: 'adapter-1', ...catalog }),
      'history/availability': (request) => {
        const query = new URL(request.url).searchParams;
        const range = { from: query.get('from'), to: query.get('to') };
        return Response.json({
          committedPosition: position(bound),
          recordingLagMs: 0,
          degraded: false,
          receiptCoverage: { requested: range, status: 'complete', covered: [range], gaps: [] },
        });
      },
      'history/recovery/query': (request) => {
        const after = Number((request.body as { after: { token: string } }).after.token);
        const end = Math.min(bound, after + recovery.pageLimit);
        return Response.json({
          through: position(bound),
          hasMore: end < bound,
          items: history.slice(after, end),
        });
      },
    }),
  );
  const { factory, hubs } = hubFactory();
  const client = new CommunicationClient({ baseUrl: 'http://test', fetch: fake.fetch, hubConnectionFactory: factory });
  await client.connect();
  const hub = hubs[0];
  if (!hub) throw new Error('no hub');
  hub.onInvoke = (_, method, args) =>
    Promise.resolve(method === 'Unsubscribe' ? true : ack((args[0] as { subscriptionId: string }).subscriptionId));

  const streams = catalog.signals.map((s) => ({ ...identity, signalId: s.id }));
  const handle = await client.subscribeSignals({
    streams,
    recovery: { mode: 'historicalBackfill', durationMs: 60_000, after: position(0) },
  });
  const state = new Map<string, { latest: SignalObservation; lastValid?: unknown }>();
  handle.onBatch((batch) => {
    for (const o of batch.observations) {
      if (o.flags.includes('duplicate') || o.flags.includes('outOfOrder')) continue;
      const lastValid = o.availability === 'present' ? o.value : state.get(o.signalId)?.lastValid;
      state.set(o.signalId, { latest: o, lastValid });
    }
  });
  const snapshot = (index: number) => {
    const envelope = {
      subscriptionId: hub.wireId(index),
      subscriptionRevision: 1,
      generation: '1',
      gatewaySessionId: 'session-1',
      boundarySequence: '7',
    };
    hub.emit('Snapshot', {
      ...envelope,
      states: streams.map((s) => ({ ...s, freshness: 'unknown', evaluatedAt: '2026-01-01T10:00:10Z' })),
    });
    hub.emit('SnapshotComplete', envelope);
  };
  snapshot(0);
  hub.simulateReconnecting();
  hub.simulateReconnected();
  await client.connect();
  await vi.waitFor(() => expect(hub.subscribeRequests()).toHaveLength(2));
  expect(hub.subscribeRequests()[1]?.includeSnapshot).toBe(true);
  await Promise.resolve();
  snapshot(1);
  await vi.waitFor(() => expect(handle.recoveries).toBe(1));

  expect(handle.recoveryError).toBeUndefined();
  expect(handle.state).toBe('live');
  expect(handle.checkpoint).toEqual(position(bound));
  expect(await handle.snapshot).toHaveLength(streams.length);
  for (const expected of recovery.expectedSnapshot) {
    const actual = state.get(expected.signalId);
    expect(actual?.latest.sourceTimestamp, expected.signalId).toBe(expected.sourceTimestamp);
    expect(actual && observationValue(actual.latest), expected.signalId).toEqual(
      expected.availability === 'absent' ? { kind: 'absent' } : { kind: expected.availability, value: expected.value },
    );
    expect(actual?.lastValid, expected.signalId).toBe(expected.lastValid);
  }
  await client.dispose();
});
