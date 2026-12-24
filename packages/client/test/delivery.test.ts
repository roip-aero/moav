import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { expect, it } from 'vitest';
import { CommunicationClient } from '../src/index.js';
import type {
  SignalBatch,
  ReportBatch,
  SubscriptionAck,
  SubscribeReportsOptions,
  SnapshotComplete,
} from '../src/index.js';
import { ack, batch, FakeFetch, hubFactory, json, systemInfo, KEY } from './helpers/fakes.js';

it('applies the shared report timeline at the ack and ignores obsolete revisions', async () => {
  const fixture = JSON.parse(
    readFileSync(new URL('../../../contracts/fixtures/delivery/v1.json', import.meta.url), 'utf8'),
  ) as {
    SubscribeReports: SubscribeReportsOptions;
    UpdateReportSubscription: SubscribeReportsOptions;
    SubscriptionAck: SubscriptionAck;
    Snapshot: SnapshotComplete & { states: unknown[] };
    ReportBatch: ReportBatch;
  };
  const { factory, hubs } = hubFactory();
  const fake = new FakeFetch().respond(json({ ...systemInfo(), gatewaySessionId: 'gw' }));
  const c = new CommunicationClient({ baseUrl: 'http://test', fetch: fake.fetch, hubConnectionFactory: factory });
  try {
    await c.connect();
    const hub = hubs[0];
    if (!hub) throw Error();
    let wire = '';
    hub.onInvoke = async (_, method, args) => {
      if (method === 'Unsubscribe') return true;
      wire = (args[0] as { subscriptionId: string }).subscriptionId;
      const update = method === 'UpdateReportSubscription';
      const result = { ...fixture.SubscriptionAck, subscriptionId: wire, revision: update ? 2 : 1 };
      hub.emit('SubscriptionAck', result);
      if (!update) hub.emit('Snapshot', { ...fixture.Snapshot, subscriptionId: wire, subscriptionRevision: 1 });
      hub.emit('SnapshotComplete', {
        ...fixture.Snapshot,
        subscriptionRevision: result.revision,
        subscriptionId: wire,
      });
      return result;
    };
    const h = await c.subscribeReports(fixture.SubscribeReports);
    expect(await h.snapshot).toEqual(fixture.Snapshot.states);
    const seen: ReportBatch[] = [];
    h.onBatch((b) => seen.push(b));
    await h.update(fixture.UpdateReportSubscription);
    expect(await h.snapshot).toEqual([]);
    hub.emit('ReportBatch', { ...fixture.ReportBatch, subscriptionId: wire, subscriptionRevision: 1 });
    for (const batchSequence of ['1', '3'])
      hub.emit('ReportBatch', { ...fixture.ReportBatch, subscriptionId: wire, batchSequence });
    expect(seen[0]).toEqual(fixture.ReportBatch);
    expect(h.staleEnvelopes).toBe(1);
    expect(h.discontinuities).toBe(1);
  } finally {
    await c.dispose();
  }
});
it('does not count global sequence jumps as loss', async () => {
  const { factory, hubs } = hubFactory();
  const c = new CommunicationClient({
    baseUrl: 'http://test',
    fetch: new FakeFetch().respond(json(systemInfo())).fetch,
    hubConnectionFactory: factory,
  });
  try {
    await c.connect();
    const hub = hubs[0];
    if (!hub) throw Error();
    hub.onInvoke = async (_, method, args) =>
      method === 'Unsubscribe' ? true : ack((args[0] as { subscriptionId: string }).subscriptionId);
    const h = await c.subscribeSignals({ streams: [KEY], delivery: 'latest', intervalMs: 100, includeSnapshot: false });
    hub.emit('SignalBatch', batch(h.subscriptionId, 1, 3));
    hub.emit('SignalBatch', batch(h.subscriptionId, 2, 700));
    expect(h.bufferedBatches).toBe(2);
    expect(h.discontinuities).toBe(0);
  } finally {
    await c.dispose();
  }
});

it.skipIf(process.env['MOAV_SKIP_INTEGRATION'] === '1')(
  'delivers only the final identity in each Latest interval',
  async () => {
    const { factory, hubs } = hubFactory();
    const client = new CommunicationClient({
      baseUrl: 'http://test',
      fetch: new FakeFetch().respond(json(systemInfo())).fetch,
      hubConnectionFactory: factory,
    });
    try {
      await client.connect();
      const hub = hubs[0];
      if (!hub) throw Error();
      hub.onInvoke = async (_, method, args) => {
        if (method === 'Unsubscribe') return true;
        const request = args[0] as { subscriptionId: string };
        const result = {
          ...ack(request.subscriptionId),
          effective: { delivery: 'latest', intervalMs: 100, includeSnapshot: false, qualityPolicy: 'allObservations' },
        };
        hub.emit('SubscriptionAck', result);
        return result;
      };
      const h = await client.subscribeSignals({
        streams: [{ providerId: 'demo.uav-a', entityId: 'unit-a', signalId: 'a.level' }],
        delivery: 'latest',
        intervalMs: 100,
        includeSnapshot: false,
      });
      const request = hub.invocations.find((i) => i.method === 'SubscribeSignals')?.args[0];
      const output = execFileSync(
        'dotnet',
        ['run', '--project', 'test/LatestTimeline/LatestTimeline.csproj', '-c', 'Release'],
        { input: JSON.stringify(request), encoding: 'utf8', windowsHide: true },
      );
      const timeline = JSON.parse(output.trim().split('\n').at(-1) ?? '') as { at: number; batch: SignalBatch }[];
      let at = 0;
      const seen: unknown[] = [];
      h.onBatch((b) => seen.push([at, b.observations.map((o) => o.ingestionSequence)]));
      for (const step of timeline) {
        at = step.at;
        hub.emit('SignalBatch', step.batch);
      }
      expect(seen).toEqual([
        [100, ['3']],
        [200, ['5']],
      ]);
      expect(h.discontinuities).toBe(0);
    } finally {
      await client.dispose();
    }
  },
  90000,
);
