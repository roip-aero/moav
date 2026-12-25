// Headless three-source acceptance walkthrough (docs/specification/simulation.md), followed by the reference BFF with two
// downstream consumers and a restart in each standalone configuration. Gateway data is read through @moav/client only.
// Usage: node scripts/m8-walkthrough.mjs [--output artifacts/m8/walkthrough.json] [--no-build]
/* global crypto */
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { clearTimeout, setTimeout } from 'node:timers';
import { parseArgs } from 'node:util';
import { build, consumer, getJson, killAll, startBff, startGateway, until } from './m8-processes.mjs';

/** The acceptance expectation. Everything else is discovered. */
const A = 'demo.uav-a';
const B = 'demo.uav-b';
const STATION = 'demo.station';

const { values: options } = parseArgs({ options: { output: { type: 'string' }, 'no-build': { type: 'boolean' } } });
const output = options.output && resolve(options.output);
const result = { status: 'running', startedAt: new Date().toISOString(), steps: [] };

function finish(status, error) {
  result.status = status;
  result.durationMs = Date.now() - Date.parse(result.startedAt);
  if (error) result.error = String(error.stack ?? error);
  if (!output) return;
  mkdirSync(dirname(output), { recursive: true });
  writeFileSync(output, `${JSON.stringify(result, null, 2)}\n`);
}

process.on('exit', killAll);
for (const signal of ['SIGINT', 'SIGTERM', 'SIGBREAK']) process.on(signal, () => process.exit(1));

// A hung step must not leave the run, or its processes, behind.
const watchdog = setTimeout(() => {
  finish('failed', new Error('The walkthrough did not finish within 12 minutes.'));
  process.exit(1);
}, 720_000);

async function step(name, action) {
  const entry = { name, status: 'running' };
  result.steps.push(entry);
  const started = Date.now();
  process.stdout.write(`- ${name} ... `);
  try {
    const value = await action();
    entry.status = 'passed';
    process.stdout.write('ok\n');
    return value;
  } catch (error) {
    entry.status = 'failed';
    process.stdout.write('FAILED\n');
    throw error;
  } finally {
    entry.durationMs = Date.now() - started;
  }
}

/** @typedef {import('@moav/client').CommunicationClient} Client */

/** @type {typeof import('@moav/client')} */
let sdk;
const clients = [];

async function connect(baseUrl) {
  const client = new sdk.CommunicationClient({ baseUrl, applicationId: 'm8-walkthrough' });
  clients.push(client);
  await client.connect();
  return client;
}

const disconnect = async () => Promise.all(clients.splice(0).map((client) => client.dispose()));

// ---- Consumer code, the same for the combined and every standalone configuration ----------------------------------------

/**
 * Every source the catalog offers, with its one comparable 'count' signal and the report that owns it.
 * @param {Client} client
 */
async function discover(client) {
  const catalog = await client.getCatalog();
  const operations = (await client.getOperations({ limit: 100 })).items;
  const origins = catalog.sources.map(({ providerId, displayName }) => {
    const signals = catalog.signals.filter(
      (s) => s.providerId === providerId && s.unit === 'count' && s.tags.includes('comparable'),
    );
    const entities = catalog.entities.filter((e) => e.providerId === providerId);
    assert.deepEqual([signals.length, entities.length], [1, 1], `comparable signal and entity of ${providerId}`);
    const [signal] = signals;
    const entityId = entities[0].id;
    return {
      id: providerId,
      name: displayName,
      signalName: signal.displayName,
      signal: { providerId, entityId, signalId: signal.id },
      report: { providerId, entityId, reportId: signal.reportId },
    };
  });
  return { revision: catalog.revision, origins, operations };
}

/**
 * Runs the one operation of a source that has the capability.
 * @param {Client} client
 */
async function control(client, operations, providerId, capability, input = {}) {
  const matches = operations.filter((o) => o.providerId === providerId && o.capabilities.includes(capability));
  assert.equal(matches.length, 1, `${capability} operations of ${providerId}`);
  const outcome = await client.execute({
    providerId,
    operationId: matches[0].id,
    operationVersion: matches[0].version,
    idempotencyKey: crypto.randomUUID(),
    input,
  });
  assert.equal(outcome.status, 'succeeded', `${matches[0].id} of ${providerId}`);
  return outcome;
}

/** Reads a subscription into a growing array until it closes. */
function collect(subscription) {
  const items = [];
  void (async () => {
    for await (const batch of subscription) items.push(...batch.observations);
  })().catch(() => undefined); // A stopped gateway ends the loop; the assertions judge what arrived.
  return items;
}

/** @param {Client} client */
const current = async (client, stream) => (await client.queryCurrentSignals([stream])).items[0];

const range = (from, to) => ({
  from: new Date(from).toISOString(),
  to: new Date(to).toISOString(),
  timeBasis: 'received',
});

/** @param {Client} client */
async function signalHistory(client, stream, from, to) {
  const page = await client.history.signals({ streams: [stream], ...range(from, to) });
  assert.equal(page.hasMore, false, 'the history interval fits one page');
  return page.items[0].items.map((item) => item.observation);
}

/** @param {Client} client */
async function reportHistory(client, report, from, to) {
  const page = await client.history.reports({ streams: [report], ...range(from, to) });
  assert.equal(page.hasMore, false, 'the history interval fits one page');
  return page.items[0].items.map((item) => item.observation);
}

/**
 * Live publication may precede persistence, so a parent is asked for until it is recorded.
 * @param {Client} client
 */
const parentOf = (client, ref) => until(`the parent of ${ref}`, () => client.history.parent(ref));

const increasing = (observations) =>
  observations.every((o, i) => i === 0 || BigInt(o.ingestionSequence) > BigInt(observations[i - 1].ingestionSequence));

const unique = (observations) => new Set(observations.map((o) => o.observationRef)).size === observations.length;

/** @param {Client} client */
async function healthOf(client) {
  const system = await client.getSystemHealth();
  return { status: system.status, of: (id) => system.sources.find((s) => s.providerId === id) };
}

/** @param {Client} client */
async function countsOf(client, providerId) {
  const counts = (await client.getSystemDiagnostics()).sources.find((s) => s.providerId === providerId);
  return Object.fromEntries(
    ['emitted', 'suppressed', 'duplicate', 'delayed', 'malformed'].map((name) => [name, Number(counts[name])]),
  );
}

// ---- The walkthrough ----------------------------------------------------------------------------------------------------

/**
 * @param {Client} client
 * @param {Client} other
 */
async function threeSources(client, other) {
  const started = Date.now() - 5_000;

  const found = await step('discover exactly three origins', async () => {
    const discovered = await discover(client);
    assert.deepEqual(discovered.origins.map((o) => o.id).sort(), [STATION, A, B].sort());
    return discovered;
  });
  const { origins, operations } = found;
  const [a, b, station] = [A, B, STATION].map((id) => origins.find((o) => o.id === id));
  const scenario = (origin, name) => control(client, operations, origin.id, 'simulation.scenario', { scenario: name });

  let subscription;
  let signals;
  const of = (id) => signals.filter((s) => s.providerId === id);
  await step('subscribe one comparable signal per origin and a report', async () => {
    subscription = await client.subscribeSignals({
      streams: origins.map((o) => o.signal),
      delivery: 'everyObservation',
    });
    signals = collect(subscription);
    const reports = collect(await client.subscribeReports({ streams: [b.report], delivery: 'everyObservation' }));
    await until(
      'live values of all three origins and the report',
      () => origins.every((o) => of(o.id).length >= 2) && reports.length > 0,
    );

    for (const origin of origins) {
      const observation = of(origin.id)[0];
      const parent = await parentOf(client, observation.observationRef);
      assert.equal(parent.item.report.providerId, origin.id, 'the parent of a signal belongs to its source');
      assert.equal(parent.item.report.reportId, origin.report.reportId);
      assert.equal(parent.item.report.entityId, origin.signal.entityId);
      const recorded = parent.item.signals.find((s) => s.signalId === origin.signal.signalId);
      assert.equal(String(recorded?.value), String(observation.value));
    }
    const parent = await parentOf(client, reports[0].observationRef);
    assert.equal(parent.item.report.providerId, B, 'the parent of the report belongs to its source');
  });

  let interruptedAt;
  await step('interrupt B: A and the station go on, only B is degraded', async () => {
    await scenario(b, 'interrupted');
    await until('B to lose its connection', async () => (await healthOf(client)).of(B).connectivity !== 'connected');
    interruptedAt = Date.now();
    const [aCount, stationCount] = [of(A).length, of(STATION).length];
    const stale = await until('B to become stale', async () => {
      const state = await current(client, b.signal);
      return state.freshness === 'stale' && state;
    });

    const health = await healthOf(client);
    assert.equal(health.status, 'degraded');
    assert.equal(health.of(B).connectivity, 'reconnecting');
    for (const origin of [a, station]) {
      assert.equal(health.of(origin.id).connectivity, 'connected', origin.id);
      assert.equal(health.of(origin.id).activity, 'active', origin.id);
      assert.equal((await current(client, origin.signal)).freshness, 'fresh', origin.id);
    }
    await until(
      'A and the station to keep updating',
      () => of(A).length >= aCount + 10 && of(STATION).length >= stationCount + 10,
    );
    assert.equal(of(B).at(-1).observationRef, stale.latest.observationRef, 'B keeps its last eligible state');
  });

  await step('restore B: snapshot and history reconcile without a duplicate current update', async () => {
    const recoveredAt = Date.now();
    await scenario(b, 'normal');
    const count = of(B).length;
    await until('B to deliver again', () => of(B).length >= count + 3);
    assert.equal((await current(client, b.signal)).freshness, 'fresh');

    // A new snapshot taken while B produces: everything after it is newer than it.
    const again = await other.subscribeSignals({ streams: [b.signal], delivery: 'everyObservation' });
    const after = collect(again);
    const [snapshot] = await again.snapshot;
    await until('updates after the snapshot', () => after.length >= 3);
    assert.ok(
      BigInt(after[0].ingestionSequence) > BigInt(snapshot.latest.ingestionSequence),
      'the snapshot state is not delivered again',
    );
    assert.ok(increasing(after) && unique(after), 'updates after the snapshot move forward');
    await again.unsubscribe();

    // Paused, so that live delivery, current state and history can be compared exactly.
    await control(client, operations, B, 'simulation.pause');
    await until('B to be paused', async () => (await healthOf(client)).of(B).activity === 'paused');
    const latest = await until('live delivery to reach current state', async () => {
      const state = (await current(client, b.signal)).latest;
      return of(B).at(-1).observationRef === state.observationRef && state;
    });
    const history = await until('history to reach current state', async () => {
      const items = await signalHistory(client, b.signal, started, Date.now() + 5_000);
      return items.at(-1)?.observationRef === latest.observationRef && items;
    });

    const live = of(B);
    assert.ok(increasing(live) && unique(live), 'no current update twice or backwards, by ingestionSequence');
    assert.ok(unique(history), 'each occurrence is recorded once');
    const recorded = new Map(history.map((s) => [s.observationRef, s.ingestionSequence]));
    for (const observation of live) {
      assert.equal(recorded.get(observation.observationRef), observation.ingestionSequence);
    }
    assert.equal(subscription.deliveryGaps.length, 0);
    const reconciled = await other.subscribeSignals({ streams: [b.signal] });
    assert.equal((await reconciled.snapshot)[0].latest.ingestionSequence, latest.ingestionSequence);
    await reconciled.unsubscribe();

    // The interruption is a hole in B's history only.
    const quietFrom = interruptedAt + 1_000;
    assert.ok(recoveredAt - quietFrom > 3_000, 'the interruption was long enough to show');
    assert.equal((await signalHistory(client, b.signal, quietFrom, recoveredAt)).length, 0);
    for (const origin of [a, station]) {
      assert.ok((await signalHistory(client, origin.signal, quietFrom, recoveredAt)).length > 0, origin.id);
    }
    await control(client, operations, B, 'simulation.resume');
  });

  await step('a station scenario leaves both UAVs on the normal path', async () => {
    const before = { [A]: await countsOf(client, A), [B]: await countsOf(client, B) };
    const mark = Date.now();
    await scenario(station, 'out-of-range');
    await until('the station scenario values', () => of(STATION).filter((s) => String(s.value) === '9999').length >= 5);
    const end = Date.now();
    const health = await healthOf(client);
    for (const uav of [a, b]) {
      assert.ok(health.of(uav.id).reasonCode.endsWith('-normal'), `${uav.id}: ${health.of(uav.id).reasonCode}`);
      const counts = await countsOf(client, uav.id);
      assert.ok(counts.emitted > before[uav.id].emitted, `${uav.id} keeps emitting`);
      for (const name of ['suppressed', 'duplicate', 'delayed', 'malformed']) {
        assert.equal(counts[name], before[uav.id][name], `${uav.id} ${name}`);
      }
      const reports = await until(`${uav.id} reports recorded during the station scenario`, async () => {
        const recorded = await reportHistory(client, uav.report, mark, end);
        return recorded.length >= 3 && recorded;
      });
      assert.ok(reports.every((r) => r.flags.length === 0));
      assert.equal(new Set(reports.map((r) => r.sourceSessionId)).size, 1);
    }
    await scenario(station, 'normal');
  });

  return found;
}

// ---- The BFF ------------------------------------------------------------------------------------------------------------

/** The BFF's streams, described the way the BFF describes them; its stream IDs are opaque. */
async function downstreamStream(bffUrl, origin) {
  const streams = await getJson(`${bffUrl}/api/gateways/primary/streams`);
  const matches = streams.filter((s) => s.source === origin.name && s.name === origin.signalName && s.unit === 'count');
  assert.equal(matches.length, 1, `downstream streams of ${origin.id}`);
  return matches[0].stream;
}

const upstreamLive = (bffUrl) =>
  until('the BFF upstream to be live', async () => (await getJson(`${bffUrl}/api/status`))[0].state === 'live');

async function twoConsumers(bffUrl, origins) {
  const streams = [];
  for (const origin of origins) streams.push(await downstreamStream(bffUrl, origin));

  const first = await consumer(bffUrl, streams);
  let second;
  try {
    second = await consumer(bffUrl, [...streams].reverse());
    await Promise.all([first.more(streams, 2), second.more(streams, 2)]);
    await first.close();
    const left = Date.now();
    await second.more(streams, 5);
    for (const stream of streams) {
      assert.ok(Date.parse(second.of(stream).at(-1).receivedTime) > left, 'readings newer than the cancellation');
    }
  } finally {
    await first.close();
    await second?.close();
  }
  return streams;
}

/** Workflow 6: the same consumer code against one standalone source, on the address the combined gateway had. */
async function standalone(baseUrl, bffUrl, combined, expected, downstream) {
  const client = await connect(baseUrl);
  const found = await discover(client);
  assert.deepEqual(
    found.origins.map((o) => o.id),
    [expected.id],
  );
  assert.deepEqual(found.origins[0].signal, expected.signal, 'the source keeps its stream identity');
  assert.notEqual(found.revision, combined.revision, 'the metadata differs');
  assert.ok(found.operations.length > 0 && found.operations.every((o) => o.providerId === expected.id));
  await control(client, found.operations, expected.id, 'simulation.sample', { count: 1 });

  // What the combined catalog offered and this one does not is a typed refusal.
  const foreign = combined.origins.find((o) => o.id !== expected.id);
  await assert.rejects(client.subscribeSignals({ streams: [foreign.signal] }), sdk.MoavSubscriptionError);
  const operation = combined.operations.find((o) => o.providerId === foreign.id);
  await assert.rejects(
    client.execute({
      providerId: foreign.id,
      operationId: operation.id,
      operationVersion: operation.version,
      idempotencyKey: crypto.randomUUID(),
      input: {},
    }),
    sdk.MoavApiError,
  );

  const values = collect(await client.subscribeSignals({ streams: [expected.signal], includeSnapshot: false }));
  await until('a live value', () => values.length > 0);
  const parent = await parentOf(client, values[0].observationRef);
  assert.equal(parent.item.report.providerId, expected.id);
  await disconnect();

  await until('the BFF to offer this source only', async () => {
    const streams = await getJson(`${bffUrl}/api/gateways/primary/streams`);
    return streams.length > 0 && streams.every((s) => s.source === expected.name);
  });
  await upstreamLive(bffUrl);
  assert.equal(await downstreamStream(bffUrl, expected), downstream, 'the same downstream stream');
  const reader = await consumer(bffUrl, [downstream]);
  try {
    await reader.more([downstream], 2);
  } finally {
    await reader.close();
  }
}

async function run(directory) {
  if (!options['no-build']) await step('build the gateway, the BFF and @moav/client', build);
  sdk = await import('@moav/client');

  let gateway = await step('start the combined gateway', () => startGateway('Demo', directory));
  const address = gateway.url;
  const port = Number(new globalThis.URL(address).port);
  let bff;
  try {
    const combined = await threeSources(await connect(address), await connect(address));
    await disconnect();

    bff = await step('start the reference BFF', () => startBff(directory, address));
    await upstreamLive(bff.url);
    const downstream = await step('two downstream consumers: cancelling one leaves the other live', () =>
      twoConsumers(bff.url, combined.origins),
    );

    for (const [type, id] of [
      ['SyntheticUavA', A],
      ['SyntheticUavB', B],
      ['GroundStation', STATION],
    ]) {
      await step(`restart as ${type} with the same consumer code`, async () => {
        await gateway.stop();
        gateway = await startGateway(type, directory, port);
        const index = combined.origins.findIndex((o) => o.id === id);
        await standalone(address, bff.url, combined, combined.origins[index], downstream[index]);
      });
    }
  } catch (error) {
    process.stderr.write(`\nGateway output:\n${gateway.tail()}\n${bff ? `BFF output:\n${bff.tail()}\n` : ''}`);
    throw error;
  } finally {
    await disconnect();
    await bff?.stop();
    await gateway.stop();
  }
}

const directory = mkdtempSync(join(tmpdir(), 'moav-m8-'));
try {
  await run(directory);
  finish('passed');
  process.stdout.write('M8 walkthrough passed.\n');
} catch (error) {
  finish('failed', error);
  process.stderr.write(`${error.stack ?? error}\n`);
  process.exitCode = 1;
} finally {
  clearTimeout(watchdog);
  killAll();
  try {
    rmSync(directory, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
  } catch {
    // A killed host can hold a database a moment longer; a leftover temporary directory fails no run.
  }
}
