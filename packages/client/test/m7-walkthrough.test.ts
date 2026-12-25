// simulation.md#three-source-acceptance-walkthrough through the TypeScript SDK against the real combined gateway with
// history, then a restart in each standalone configuration. Origins, entities, streams and operations all come from
// discovery. Skip with MOAV_SKIP_INTEGRATION=1.
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterAll, describe, expect, it, vi } from 'vitest';
import { CommunicationClient } from '../src/index.js';
import type { ReportKey, SignalObservation, StreamKey, SystemHealth } from '../src/index.js';
import { startGateway } from './helpers/gateway.js';
import type { GatewayProcess } from './helpers/gateway.js';

const skip = process.env['MOAV_SKIP_INTEGRATION'] === '1';

/** One discovered source and the streams the walkthrough reads from it. */
interface Origin {
  readonly id: string;
  readonly signal: StreamKey;
  readonly report: ReportKey;
}

function must<T>(value: T | null | undefined): T {
  if (value === null || value === undefined) throw new Error('Expected a value');
  return value;
}

const start = (type: string, directory: string): Promise<GatewayProcess> =>
  startGateway(120_000, false, {
    Provider__Type: type,
    Provider__Seed: '17',
    Provider__IntervalMs: '200',
    History__Path: join(directory, 'history.sqlite'),
    Requests__Path: join(directory, 'requests.db'),
    // Standalone A offers its simulation controls with the dataset the combined adapter runs.
    ...(type === 'SyntheticUavA' ? { Provider__Dataset: 'Simulation' } : {}),
  });

const until = <T>(condition: () => T | Promise<T>): Promise<T> =>
  vi.waitFor(condition, { timeout: 30_000, interval: 50 });

const assert = (condition: boolean, what: string): void => {
  if (!condition) throw new Error(`Still waiting for ${what}`);
};

/** Everything discovery offers about the sources, by the same code for every configuration. */
async function discover(client: CommunicationClient) {
  const catalog = await client.getCatalog();
  const origins = catalog.sources.map(({ providerId }): Origin => {
    const signals = catalog.signals.filter(
      (s) => s.providerId === providerId && s.unit === 'count' && s.tags.includes('comparable'),
    );
    const entities = catalog.entities.filter((e) => e.providerId === providerId);
    expect([signals.length, entities.length]).toEqual([1, 1]);
    const [signal, entity] = [must(signals[0]), must(entities[0])];
    return {
      id: providerId,
      signal: { providerId, entityId: entity.id, signalId: signal.id },
      report: { providerId, entityId: entity.id, reportId: signal.reportId },
    };
  });
  const operations = (await client.getOperations({ limit: 100 })).items;
  return { catalog, origins, operations };
}

type Operations = Awaited<ReturnType<typeof discover>>['operations'];

async function control(
  client: CommunicationClient,
  operations: Operations,
  providerId: string,
  capability: string,
  input: Record<string, unknown>,
): Promise<string> {
  const matches = operations.filter((o) => o.providerId === providerId && o.capabilities.includes(capability));
  expect(matches).toHaveLength(1);
  const operation = must(matches[0]);
  const outcome = await client.execute({
    providerId,
    operationId: operation.id,
    operationVersion: operation.version,
    idempotencyKey: crypto.randomUUID(),
    input,
  });
  expect(outcome.status).toBe('succeeded');
  return outcome.requestId;
}

async function current(client: CommunicationClient, stream: StreamKey) {
  return must((await client.queryCurrentSignals([stream])).items[0]);
}

const range = (from: number, to: number) =>
  ({ from: new Date(from).toISOString(), to: new Date(to).toISOString(), timeBasis: 'received' }) as const;

async function signalHistory(client: CommunicationClient, stream: StreamKey, from: number, to: number) {
  const page = await client.history.signals({ streams: [stream], ...range(from, to) });
  expect(page.hasMore).toBe(false);
  return must(page.items[0]).items.map((i) => i.observation);
}

async function reportHistory(client: CommunicationClient, report: ReportKey, from: number, to: number) {
  const page = await client.history.reports({ streams: [report], ...range(from, to) });
  expect(page.hasMore).toBe(false);
  return must(page.items[0]).items.map((i) => i.observation);
}

/** Live publication may precede persistence, so a parent is asked for until it is recorded. */
const parentOf = (client: CommunicationClient, ref: string) => until(() => client.history.parent(ref));

/** Reads a subscription into a growing array until it closes. */
function collect<T>(subscription: AsyncIterable<{ readonly observations: readonly T[] }>): T[] {
  const items: T[] = [];
  void (async () => {
    for await (const batch of subscription) items.push(...batch.observations);
  })().catch(() => undefined); // A stopped gateway ends the loop; the assertions judge what arrived.
  return items;
}

describe.skipIf(skip)('M7 three-source walkthrough', { timeout: 600_000 }, () => {
  const directory = mkdtempSync(join(tmpdir(), 'moav-m7-'));
  let gateway: GatewayProcess | undefined;
  const clients: CommunicationClient[] = [];

  const connect = async (): Promise<CommunicationClient> => {
    const client = new CommunicationClient({ baseUrl: must(gateway).baseUrl, applicationId: 'm7-walkthrough' });
    clients.push(client);
    await client.connect();
    return client;
  };

  const shutDown = async (): Promise<void> => {
    await Promise.all(clients.splice(0).map((c) => c.dispose()));
    await gateway?.stop();
    gateway = undefined;
  };

  afterAll(async () => {
    await shutDown();
    rmSync(directory, { recursive: true, force: true, maxRetries: 5 });
  }, 60_000);

  it('keeps three sources isolated and their history through standalone restarts', async () => {
    gateway = await start('Demo', directory);
    const client = await connect();
    const other = await connect();
    const started = Date.now() - 5_000;

    const { catalog, origins, operations } = await discover(client);
    expect(new Set(origins.map((o) => o.id)).size).toBe(3);
    const [a, b, station] = [must(origins[0]), must(origins[1]), must(origins[2])];
    const adapter = (await client.getSystemInfo()).adapterInstanceId;

    const seen: SystemHealth[] = [];
    const seenByOther: SystemHealth[] = [];
    await client.subscribeHealth((value) => void seen.push(value));
    await other.subscribeHealth((value) => void seenByOther.push(value));
    const health = (all: SystemHealth[], id: string) => all.at(-1)?.sources.find((s) => s.providerId === id);

    // One client: three comparable signals, then a report.
    const subscription = await client.subscribeSignals({
      streams: origins.map((o) => o.signal),
      delivery: 'everyObservation',
    });
    const signals = collect(subscription);
    const reports = collect(await client.subscribeReports({ streams: [b.report], delivery: 'everyObservation' }));
    const of = (id: string): SignalObservation[] => signals.filter((s) => s.providerId === id);
    const newest = (id: string) => must(of(id).at(-1)).observationRef;
    await until(() =>
      assert(
        origins.every((o) => of(o.id).length >= 2) && reports.length > 0,
        'live values from all three sources and the report',
      ),
    );

    // Each parent reference resolves to the report of its own source.
    const first = new Map<string, SignalObservation>();
    for (const origin of origins) {
      const observation = must(of(origin.id)[0]);
      first.set(origin.id, observation);
      const parent = await parentOf(client, observation.observationRef);
      expect(parent.item.report).toMatchObject({
        providerId: origin.id,
        reportId: origin.report.reportId,
        entityId: origin.signal.entityId,
      });
      const recorded = parent.item.signals.find((s) => s.signalId === origin.signal.signalId);
      expect(String(recorded?.value)).toBe(String(observation.value));
    }
    const reported = must(reports[0]);
    expect(reported.providerId).toBe(b.id);
    expect((await parentOf(client, reported.observationRef)).item.report.providerId).toBe(b.id);

    // Interrupt B through its discovered scenario operation.
    const scenario = (providerId: string, name: string) =>
      control(client, operations, providerId, 'simulation.scenario', { scenario: name });
    const interruptedRequest = await scenario(b.id, 'interrupted');
    await until(() =>
      assert(
        [seen, seenByOther].every((all) => health(all, b.id)?.connectivity === 'reconnecting'),
        'both clients to see B reconnecting',
      ),
    );
    const interruptedAt = Date.now();
    const [aCount, stationCount] = [of(a.id).length, of(station.id).length];
    const stale = await until(async () => {
      const state = await current(client, b.signal);
      assert(state.freshness === 'stale', 'B to become stale');
      return state;
    });
    for (const origin of [a, station]) {
      expect((await current(client, origin.signal)).freshness).toBe('fresh');
      expect(health(seen, origin.id)).toMatchObject({ connectivity: 'connected', activity: 'active' });
    }
    expect(of(a.id).length).toBeGreaterThan(aCount + 10);
    expect(of(station.id).length).toBeGreaterThan(stationCount + 10);
    expect(newest(b.id)).toBe(must(stale.latest).observationRef);

    // Recover: B delivers again.
    const recoveredAt = Date.now();
    await scenario(b.id, 'normal');
    const bCount = of(b.id).length;
    await until(() => assert(of(b.id).length >= bCount + 3, 'B to deliver again'));
    expect((await current(client, b.signal)).freshness).toBe('fresh');

    // Pause B so current state, history and a new snapshot can be compared. Both clients see the pause.
    const pauseRequest = await control(client, operations, b.id, 'simulation.pause', {});
    await until(() =>
      assert(
        [seen, seenByOther].every((all) => health(all, b.id)?.activity === 'paused'),
        'both clients to see B paused',
      ),
    );
    const latest = await until(async () => {
      const state = must((await current(client, b.signal)).latest);
      assert(newest(b.id) === state.observationRef, 'live delivery to reach current state');
      return state;
    });
    const history = await until(async () => {
      const items = await signalHistory(client, b.signal, started, Date.now() + 5_000);
      assert(items.at(-1)?.observationRef === latest.observationRef, 'history to reach current state');
      return items;
    });
    const again = await other.subscribeSignals({ streams: [b.signal] });
    expect((await again.snapshot)[0]?.latest?.observationRef).toBe(latest.observationRef);
    await again.unsubscribe();

    // No current update was delivered twice, none went backwards and each one is recorded once.
    const live = of(b.id);
    const liveRefs = live.map((s) => s.observationRef);
    expect(new Set(liveRefs).size).toBe(liveRefs.length);
    const sequences = live.map((s) => BigInt(s.ingestionSequence));
    expect(sequences.every((s, i) => i === 0 || s > must(sequences[i - 1]))).toBe(true);
    const recordedRefs = history.map((s) => s.observationRef);
    expect(new Set(recordedRefs).size).toBe(recordedRefs.length);
    expect(recordedRefs).toEqual(expect.arrayContaining(liveRefs));
    expect(subscription.deliveryGaps).toHaveLength(0);

    // The interruption is a visible hole in B's history only, and in B's own occurrence numbering.
    const quietFrom = interruptedAt + 1_000;
    expect(recoveredAt - quietFrom).toBeGreaterThan(3_000);
    expect(await signalHistory(client, b.signal, quietFrom, recoveredAt)).toHaveLength(0);
    expect((await signalHistory(client, a.signal, quietFrom, recoveredAt)).length).toBeGreaterThan(0);
    expect((await signalHistory(client, station.signal, quietFrom, recoveredAt)).length).toBeGreaterThan(0);
    const numbers = (await reportHistory(client, b.report, started, Date.now() + 5_000)).map((r) =>
      Number(must(r.observationId).split('-').at(-1)),
    );
    expect(numbers.some((n, i) => i > 0 && n - must(numbers[i - 1]) > 10)).toBe(true);
    await control(client, operations, b.id, 'simulation.resume', {});

    // A station scenario change reaches the station and neither UAV.
    const mark = Date.now();
    const stationRequest = await scenario(station.id, 'out-of-range');
    await until(() =>
      assert(of(station.id).filter((s) => String(s.value) === '9999').length >= 5, 'the station scenario values'),
    );
    const end = Date.now();
    for (const origin of [a, b]) {
      const items = await reportHistory(client, origin.report, mark, end);
      expect(items.length).toBeGreaterThanOrEqual(3);
      expect(items.every((r) => r.flags.length === 0)).toBe(true);
      expect(new Set(items.map((r) => r.sourceSessionId)).size).toBe(1);
      expect(of(origin.id).every((s) => s.flags.length === 0)).toBe(true);
      expect(health(seen, origin.id)).toMatchObject({ connectivity: 'connected' });
    }
    await scenario(station.id, 'normal');

    // The changes are in the request history of the second client, with their owning source.
    const requests = (await other.listRequests({ limit: 100 })).items;
    for (const [requestId, providerId] of [
      [interruptedRequest, b.id],
      [pauseRequest, b.id],
      [stationRequest, station.id],
    ]) {
      expect(requests.find((r) => r.requestId === requestId)).toMatchObject({ providerId, status: 'succeeded' });
    }

    // Ends before any standalone gateway records into the same database.
    const ended = Date.now();
    await shutDown();

    for (const [type, expected] of [
      ['SyntheticUavA', a],
      ['SyntheticUavB', b],
      ['GroundStation', station],
    ] as const) {
      gateway = await start(type, directory);
      const standalone = await connect();
      const found = await discover(standalone);
      expect(found.origins).toEqual([expected]);
      expect((await standalone.getSystemInfo()).adapterInstanceId).not.toBe(adapter);
      expect(found.catalog.revision).not.toBe(catalog.revision);
      expect(found.operations.length).toBeGreaterThan(0);
      expect(found.operations.every((o) => o.providerId === expected.id)).toBe(true);

      const next = await standalone.subscribeSignals({ streams: [expected.signal], includeSnapshot: false });
      const values = collect(next);
      await until(() => assert(values.length > 0, 'a live value'));
      expect(values[0]?.catalogRevision).toBe(found.catalog.revision);

      // The combined run's records keep their origin and revision.
      const old = must(first.get(expected.id));
      const items = await signalHistory(standalone, expected.signal, started, ended);
      expect(items.find((s) => s.observationRef === old.observationRef)).toBeDefined();
      expect(items.every((s) => s.providerId === expected.id && s.catalogRevision === catalog.revision)).toBe(true);
      const parent = await standalone.history.parent(old.observationRef);
      expect(parent.item.report).toMatchObject({ providerId: expected.id, catalogRevision: catalog.revision });
      await shutDown();
    }
  });
});
