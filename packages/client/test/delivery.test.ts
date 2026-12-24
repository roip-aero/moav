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
import { ack, batch, FakeFetch, hubFactory, json, observation, systemInfo, KEY } from './helpers/fakes.js';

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

// The gateway test LatestCoalescingTests proves that the real dispatcher produces these batches.
it('delivers the identities of the shared Latest timeline without counting coalescing as loss', async () => {
  const timeline = JSON.parse(
    readFileSync(new URL('../../../contracts/fixtures/latest-timeline/v1.json', import.meta.url), 'utf8'),
  ) as {
    stream: typeof KEY;
    intervalMs: number;
    batches: { batchSequence: string; observations: { ingestionSequence: string; value: number }[] }[];
  };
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
    hub.onInvoke = async (_, method, args) =>
      method === 'Unsubscribe' ? true : ack((args[0] as { subscriptionId: string }).subscriptionId);
    const h = await client.subscribeSignals({
      streams: [timeline.stream],
      delivery: 'latest',
      intervalMs: timeline.intervalMs,
      includeSnapshot: false,
    });
    const seen: SignalBatch[] = [];
    h.onBatch((b) => seen.push(b));
    for (const expected of timeline.batches)
      hub.emit('SignalBatch', {
        ...batch(h.subscriptionId, Number(expected.batchSequence)),
        observations: expected.observations.map((o) => ({
          ...observation(Number(o.ingestionSequence), o.value),
          ...timeline.stream,
        })),
      });
    expect(seen).toMatchObject(
      timeline.batches.map((b) => ({
        batchSequence: b.batchSequence,
        observations: b.observations.map(({ ingestionSequence, value }) => ({
          ...timeline.stream,
          ingestionSequence,
          value,
        })),
      })),
    );
    expect(h.discontinuities).toBe(0);
  } finally {
    await client.dispose();
  }
});
