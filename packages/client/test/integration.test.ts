import { inflateRawSync } from 'node:zlib';
// Runs the SDK against the real gateway with synthetic provider A. Skip with MOAV_SKIP_INTEGRATION=1.
// Fixture identities appear only here, in test code; the SDK itself discovers them.
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import {
  CommunicationClient,
  createSignalRConnection,
  MoavApiError,
  MoavDisposedError,
  MoavSubscriptionError,
  valuePresence,
} from '../src/index.js';
import type { HubConnectionLike, SignalObservation, StreamKey } from '../src/index.js';
import { startGateway } from './helpers/gateway.js';
import type { GatewayProcess } from './helpers/gateway.js';

const skip = process.env['MOAV_SKIP_INTEGRATION'] === '1';
const LEVEL: StreamKey = { providerId: 'demo.uav-a', entityId: 'unit-a', signalId: 'a.level' };
const sleep = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

async function until<T>(
  probe: () => T | undefined | Promise<T | undefined>,
  timeoutMs: number,
  what: string,
): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  for (;;) {
    const value = await probe();
    if (value !== undefined) {
      return value;
    }
    if (Date.now() > deadline) {
      throw new Error(`Timed out after ${timeoutMs} ms waiting for ${what}.`);
    }
    await sleep(50);
  }
}

describe.skipIf(skip)('integration with the real gateway', { timeout: 60_000 }, () => {
  let gateway: GatewayProcess | undefined;
  const clients: CommunicationClient[] = [];
  const connections: HubConnectionLike[] = [];

  const newClient = (): CommunicationClient => {
    if (!gateway) {
      throw new Error('gateway not started');
    }
    const client = new CommunicationClient({
      baseUrl: gateway.baseUrl,
      applicationId: 'moav-client-tests',
      hubConnectionFactory: (options) => {
        const connection = createSignalRConnection(options);
        connections.push(connection);
        return connection;
      },
    });
    clients.push(client);
    return client;
  };

  beforeAll(async () => {
    gateway = await startGateway(90_000);
  }, 120_000);

  afterAll(async () => {
    await Promise.allSettled(clients.map((c) => c.dispose()));
    await gateway?.stop();
  }, 30_000);

  it('reads recorded parents, aggregates and exports without connecting', async () => {
    const client = newClient();
    const from = new Date(Date.now() - 60000).toISOString();
    const after = (await client.history.availability()).committedPosition;
    const page = await until(
      async () => {
        const p = await client.history.recovery({ after, limit: 1 });
        return p.items.length ? p : undefined;
      },
      10000,
      'recording',
    );
    const first = page.items[0];
    if (!first) throw new Error('missing occurrence');
    const ref = first.report.observationRef;
    expect((await client.history.parent(ref)).item.report.observationRef).toBe(ref);
    const q = { from, to: new Date(Date.now() + 1000).toISOString(), streams: [LEVEL], timeBasis: 'received' as const };

    const transitions = await client.history.signals({
      ...q,
      streams: [{ ...LEVEL, signalId: 'a.available' }],
      mode: 'stateTransitions',
    });
    expect(transitions.items[0]?.items[0]?.observation.value).toBeTypeOf('boolean');
    const reports = await client.history.reports({
      ...q,
      streams: [{ providerId: LEVEL.providerId, entityId: 'unit-a', reportId: 'a.overview' }],
    });
    const raw = await client.history.signals(q);
    const sample = raw.items[0]?.items[0];
    if (!sample) throw new Error('empty history');
    expect(
      (await client.history.signals({ ...q, mode: 'numericBuckets', bucketWidthMs: 1000 })).items[0]?.buckets?.length,
    ).toBeGreaterThan(0);

    expect(reports.items[0]?.items[0]?.observation.observationRef).toBe(sample.observation.observationRef);
    const paged = [];
    for await (const p of client.history.signalPages({ ...q, limit: 1 })) paged.push(...(p.items[0]?.items ?? []));
    expect(paged[0]).toEqual(sample);
    for (const format of ['csv', 'zip'] as const) {
      const bytes: Uint8Array[] = [];
      for await (const part of client.history.export({ ...q, format })) bytes.push(part);

      const archive = Buffer.concat(bytes);
      const text = archive.toString();
      if (format === 'zip') {
        const entries = new Map<string, string>();
        for (let i = archive.readUInt32LE(archive.length - 6); archive.readUInt32LE(i) === 0x02014b50;) {
          const nameLength = archive.readUInt16LE(i + 28);
          const name = archive.toString('utf8', i + 46, i + 46 + nameLength);
          const local = archive.readUInt32LE(i + 42);
          const start = local + 30 + archive.readUInt16LE(local + 26) + archive.readUInt16LE(local + 28);
          const data = archive.subarray(start, start + archive.readUInt32LE(i + 20));
          entries.set(name, (archive.readUInt16LE(i + 10) === 8 ? inflateRawSync(data) : data).toString());
          i += 46 + nameLength + archive.readUInt16LE(i + 30) + archive.readUInt16LE(i + 32);
        }
        for (const name of ['signals.ndjson', 'reports.ndjson'])
          expect(entries.get(name)).toContain(sample.observation.observationRef);
        expect(entries.get('catalog.json')).toContain(LEVEL.signalId);
        expect([...entries.keys()].some((k) => k.startsWith('schemas/'))).toBe(true);
      }
      expect(text).toContain(format === 'csv' ? sample.observation.observationRef : 'manifest.json');
    }
    expect(client.connectionState).toBe('disconnected');
  });
  it('shares a connection and replaces reports atomically', async () => {
    const client = newClient();
    await client.connect();
    const stream = { providerId: LEVEL.providerId, entityId: 'unit-a', reportId: 'a.overview' };
    const h = await client.subscribeReports({ streams: [stream] });
    expect((await h.snapshot)[0]?.reportId).toBe(stream.reportId);
    const s = await client.subscribeSignals({ streams: [LEVEL] });
    expect(h.ack.generation).toBe(s.ack.generation);
    await expect(h.update({ streams: [{ ...stream, reportId: 'missing' }] })).rejects.toBeInstanceOf(
      MoavSubscriptionError,
    );
    expect(h.ack.revision).toBe(1);
    await h.update({ streams: [stream], includeSnapshot: false });
    expect(h.ack.revision).toBe(2);
    for await (const batch of h) {
      expect(batch.observations[0]?.reportId).toBe(stream.reportId);
      break;
    }
    await s.update({ streams: [LEVEL], includeSnapshot: false });
    expect(s.ack.revision).toBe(2);
  });
  it('discovers system info, catalog and descriptors', async () => {
    const client = newClient();
    const info = await client.getSystemInfo();
    expect(info.apiVersion.split('.')[0]).toBe('1');
    expect(info.providerIds).toContain(LEVEL.providerId);
    expect(info.catalogRevision).toBe('demo-a-r1');

    const catalog = await client.getCatalog();
    expect(catalog.revision).toBe('demo-a-r1');
    expect(catalog.schemas).toBeUndefined();
    const level = catalog.signals.find((s) => s.providerId === LEVEL.providerId && s.id === LEVEL.signalId);
    expect(level).toMatchObject({ valueType: 'int32', reportId: 'a.overview', unit: 'count' });
    // Revalidation answers 304 and returns the cached manifest.
    expect(await client.getCatalog()).toBe(catalog);
    expect((await client.getCatalog({ view: 'full' })).schemas?.length).toBeGreaterThan(0);

    const signals: string[] = [];
    for await (const signal of client.signals({ providerId: LEVEL.providerId, pageSize: 1 })) {
      signals.push(signal.id);
    }
    expect(signals.sort()).toEqual(catalog.signals.map((s) => s.id).sort());
    const entities: string[] = [];
    for await (const entity of client.entities({ pageSize: 1 })) {
      entities.push(entity.id);
    }
    expect(entities).toHaveLength(catalog.entities.length);
  });

  it('delivers a live observation that matches the REST current state', async () => {
    const client = newClient();
    await client.connect();
    expect(client.connectionState).toBe('connected');
    const seen = new Map<string, SignalObservation>();
    const handle = await client.subscribeSignals({
      streams: [LEVEL],
      delivery: 'everyObservation',
      includeSnapshot: true,
    });
    handle.onBatch((batch) => {
      for (const observation of batch.observations) {
        seen.set(observation.observationRef, observation);
      }
    });
    expect(handle.ack.accepted).toBe(true);
    expect(handle.ack.subscriptionId).toBe(handle.subscriptionId);

    const snapshot = await handle.snapshot;
    expect(snapshot).toHaveLength(1);
    const snapshotLatest = snapshot[0]?.latest;
    expect(snapshot[0]).toMatchObject({
      providerId: LEVEL.providerId,
      entityId: LEVEL.entityId,
      signalId: LEVEL.signalId,
    });
    if (snapshotLatest) {
      expect(typeof snapshotLatest.ingestionSequence).toBe('string');
    }

    // Anchor on a REST current state admitted after the snapshot boundary, then wait for the same occurrence live.
    let match: { rest: SignalObservation; live: SignalObservation } | undefined;
    const deadline = Date.now() + 20_000;
    while (!match && Date.now() < deadline) {
      const current = await client.queryCurrentSignals([LEVEL]);
      const latest = current.items[0]?.latest;
      if (!latest || latest.observationRef === snapshotLatest?.observationRef) {
        await sleep(100);
        continue;
      }
      const live = await until(
        () => seen.get(latest.observationRef),
        5_000,
        `observation ${latest.observationRef}`,
      ).catch(() => undefined);
      if (live) {
        match = { rest: latest, live };
      }
    }
    expect(match, 'a live batch observation matching the REST current state').toBeDefined();
    const { rest, live } = match as { rest: SignalObservation; live: SignalObservation };
    expect(live.providerId).toBe(rest.providerId);
    expect(live.entityId).toBe(rest.entityId);
    expect(live.signalId).toBe(rest.signalId);
    expect(live.sourceTimestamp).toBe(rest.sourceTimestamp);
    expect(live.value).toEqual(rest.value);
    expect(live.ingestionSequence).toBe(rest.ingestionSequence);
    expect(valuePresence(live)).toBe(rest.availability);
    expect(typeof live.sourceTimestamp).toBe('string');
    expect(typeof live.ingestionSequence).toBe('string');

    await handle.dispose();
    expect(handle.state).toBe('closed');
  });

  it('rejects an unknown stream atomically with per-stream reasons', async () => {
    const client = newClient();
    await client.connect();
    const unknown: StreamKey = { providerId: 'demo.uav-a', entityId: 'unit-a', signalId: 'a.does-not-exist' };
    const error = await client.subscribeSignals({ streams: [LEVEL, unknown] }).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavSubscriptionError);
    const subscriptionError = error as MoavSubscriptionError;
    expect(subscriptionError.rejections).toHaveLength(1);
    expect(subscriptionError.rejections[0]?.stream).toEqual(unknown);
    expect(subscriptionError.rejections[0]?.code).toBe(subscriptionError.code);
    expect(subscriptionError.code).toMatch(/^[A-Z_]+$/);
    expect(client.activeSubscriptionCount).toBe(0);

    const restError = await client.queryCurrentSignals([unknown]).catch((e: unknown) => e);
    expect(restError).toBeInstanceOf(MoavApiError);
    expect((restError as MoavApiError).status).toBe(400);
    expect((restError as MoavApiError).rejections[0]?.stream).toEqual(unknown);
    expect((restError as MoavApiError).traceId).toBeTruthy();
  });

  it('releases subscriptions on handle and client disposal', async () => {
    const client = newClient();
    await client.connect();
    const connection = connections.at(-1);
    expect(connection?.state).toBe('Connected');
    const handle = await client.subscribeSignals({
      streams: [LEVEL],
      delivery: 'everyObservation',
      includeSnapshot: false,
    });
    let delivered = 0;
    handle.onBatch(() => {
      delivered++;
    });
    await until(() => (delivered > 0 ? true : undefined), 10_000, 'a first live batch');

    // Count raw hub events for this subscription, below the SDK's routing.
    let raw = 0;
    let counting = false;
    connection?.on('SignalBatch', (batch: { subscriptionId: string }) => {
      if (counting && batch.subscriptionId === handle.subscriptionId) {
        raw++;
      }
    });
    await handle.dispose();
    await handle.dispose();
    expect(handle.state).toBe('closed');
    expect(client.activeSubscriptionCount).toBe(0);
    // Same connection: the gateway no longer knows the subscription.
    expect(await connection?.invoke<boolean>('Unsubscribe', handle.subscriptionId)).toBe(false);
    const afterDispose = delivered;
    await sleep(200); // let a batch already on the wire drain
    counting = true;
    await sleep(800); // the provider produces every 100 ms
    expect(raw).toBe(0);
    expect(delivered).toBe(afterDispose);

    await client.dispose();
    await client.dispose();
    expect(client.connectionState).toBe('disposed');
    expect(connection?.state).toBe('Disconnected');
    await expect(client.getSystemInfo()).rejects.toBeInstanceOf(MoavDisposedError);
  });
});
