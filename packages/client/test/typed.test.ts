import { parity } from './parity.js';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { CommunicationClient, MoavValidationError, parseJson } from '../src/index.js';
import type { LogicalValueType, TypedContract, TypedSignalContract } from '../src/index.js';
import { ack, byPath, FakeFetch, hubFactory, json, systemInfo } from './helpers/fakes.js';
import { repoRoot } from './helpers/gateway.js';

function load(name: string): unknown {
  return parseJson(readFileSync(join(repoRoot, 'contracts/fixtures/sdk-parity/v1', name), 'utf8'));
}
interface Read {
  name: string;
  entityId: string;
  signalId: string;
  requestedType: LogicalValueType;
  schemaVersion: number;
  outcome: string;
  value?: unknown;
  lastValid?: unknown;
}
const cases = load('cases.json') as { typedReads: Read[] };
const catalog = load('catalog.json') as { revision: string; schemas: { schemaId: string; version: number }[] };
const manifest = { apiVersion: '1.0', adapterInstanceId: 'adapter-1', ...catalog };
type Wire = { request: { streams: never[] }; response: { items: Record<string, unknown>[] } };
const wire = load('wire.json') as { signals: Wire; reports: Wire };
const RIG = { providerId: 'demo.parity', entityId: 'rig-1', reportId: 'parity.packet' };
const RATIO = { providerId: 'demo.parity', entityId: 'rig-1', signalId: 'parity.ratio' };

const anything = (value: unknown): value is unknown => value !== undefined;
interface Packet {
  counter: string;
}
const packet = (value: unknown): value is Packet => typeof (value as Packet).counter === 'string';
const report: TypedContract<Packet> = { schemaVersion: 1, schemaId: 'parity.packet', validate: packet };
const ratio: TypedSignalContract<number> = {
  schemaVersion: 1,
  valueType: 'float64',
  validate: (v): v is number => typeof v === 'number',
};

const clients: CommunicationClient[] = [];
afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose()));
});

function setup(overrides: { data?: unknown; revision?: string; signal?: Record<string, unknown> } = {}) {
  const current = {
    ...wire.reports.response,
    items: wire.reports.response.items.map((item) =>
      item['latest']
        ? {
            ...item,
            latest: {
              ...(item['latest'] as object),
              ...(overrides.data !== undefined ? { data: overrides.data } : {}),
              ...(overrides.revision ? { catalogRevision: overrides.revision } : {}),
            },
          }
        : item,
    ),
  };
  const fake = new FakeFetch().respond((request) => {
    const body = request.body as { streams: { entityId: string; signalId?: string; reportId?: string }[] } | undefined;
    const pick = (all: Record<string, unknown>[], key: 'signalId' | 'reportId') =>
      (body?.streams ?? []).map((s) => all.find((i) => i['entityId'] === s.entityId && i[key] === s[key]));
    return byPath({
      'system/info': json({
        ...systemInfo(),
        gatewaySessionId: 'gw-fixture',
        catalogRevision: catalog.revision,
      }),
      catalog: json(manifest),
      'schemas/parity.packet/versions/1': json(catalog.schemas[0]),
      'current/signals/query': json({
        ...wire.signals.response,
        items: pick(wire.signals.response.items, 'signalId').map((item) => ({ ...item, ...overrides.signal })),
      }),
      'current/reports/query': json({ ...current, items: pick(current.items, 'reportId') }),
    })(request);
  });
  const { factory, hubs } = hubFactory();
  const client = new CommunicationClient({
    baseUrl: 'http://gateway.test',
    fetch: fake.fetch,
    hubConnectionFactory: factory,
  });
  clients.push(client);
  const paths = () => fake.requests.map((r) => new URL(r.url).pathname.replace('/api/v1/', ''));
  return { client, hubs, paths };
}

describe('typed reads over the shared fixtures', () => {
  it.each(cases.typedReads)('signal: $name', async (read) => {
    const { client, hubs } = setup();
    const result = await client.readSignal(
      { providerId: 'demo.parity', entityId: read.entityId, signalId: read.signalId },
      { schemaVersion: read.schemaVersion, valueType: read.requestedType, validate: anything },
    );
    expect(result.outcome).toBe(read.outcome);
    if (result.outcome === 'value') expect(result.value).toBe(read.value);
    if (result.outcome === 'null' || result.outcome === 'absent') expect(result.lastValid).toBe(read.lastValid);
    expect(hubs).toHaveLength(0);
  });

  it('rejects unverified report and last-valid revisions', async () => {
    const state = wire.signals.response.items.find((i) => i['signalId'] === RATIO.signalId);
    const { client } = setup({
      revision: 'previous',
      signal: { lastValid: { ...(state?.['lastValid'] as object), catalogRevision: 'previous' } },
    });
    expect((await client.readReport(RIG, report)).outcome).toBe('schemaMismatch');
    expect((await client.readSignal(RATIO, ratio)).outcome).toBe('schemaMismatch');
  });

  it('reads a schema-validated report, fetching the schema once and only when needed', async () => {
    const { client, paths } = setup();
    await client.resolveReports();
    expect(paths()).not.toContain('schemas/parity.packet/versions/1');

    const [first, second] = await Promise.all([client.readReport(RIG, report), client.readReport(RIG, report)]);
    await client.readReport(RIG, report);

    expect(first).toMatchObject({ outcome: 'value', value: { counter: '9223372036854775807', ratio: null } });
    expect(second.outcome).toBe('value');
    expect(first.outcome === 'value' && 'note' in (first.value as object)).toBe(false);
    expect(paths().filter((p) => p.startsWith('schemas/'))).toHaveLength(1);
  });

  it('keeps unavailable and mismatched reports apart from values', async () => {
    const { client } = setup();
    expect(await client.readReport({ ...RIG, entityId: 'rig-2' }, report)).toEqual({ outcome: 'unavailable' });
    expect(await client.readReport(RIG, { ...report, schemaVersion: 2 })).toMatchObject({
      outcome: 'schemaMismatch',
      actualVersion: 1,
    });
    expect(await client.readReport(RIG, { ...report, schemaId: 'other' })).toMatchObject({
      outcome: 'schemaMismatch',
    });
  });

  it('rejects data that violates the schema before the runtime validator sees it', async () => {
    const { client } = setup({ data: { counter: 1 } });
    let called = false;
    const spy = (v: unknown): v is Packet => {
      called = true;
      return packet(v);
    };
    await expect(client.readReport(RIG, { ...report, validate: spy })).rejects.toBeInstanceOf(MoavValidationError);
    expect(called).toBe(false);
  });

  it.each([
    () => false,
    () => {
      throw new Error('boom');
    },
  ])('rejects data the runtime validator does not accept', async (validate) => {
    const { client } = setup();
    await expect(
      client.readReport(RIG, { ...report, validate: validate as unknown as typeof packet }),
    ).rejects.toBeInstanceOf(MoavValidationError);
  });
});

describe('typed subscriptions', () => {
  async function subscribe<S>(run: (client: CommunicationClient) => Promise<S>) {
    const context = setup();
    await context.client.connect();
    const hub = context.hubs[0];
    if (!hub) throw new Error('no hub');
    const confirm = (id: string) => ({ ...ack(id), gatewaySessionId: 'gw-fixture' });
    hub.onInvoke = (_, method, args) => {
      if (method === 'Unsubscribe') return Promise.resolve(true);
      const result = confirm((args[0] as { subscriptionId: string }).subscriptionId);
      // FakeHub acknowledges SubscribeSignals itself.
      if (method === 'SubscribeReports') hub.emit('SubscriptionAck', result);
      return Promise.resolve(result);
    };
    const handle = await run(context.client);
    const request = hub.invocations[0]?.args[0] as { subscriptionId: string };
    const envelope = {
      gatewaySessionId: 'gw-fixture',
      generation: '1',
      subscriptionId: request.subscriptionId,
      subscriptionRevision: 1,
    };
    return { ...context, hub, handle, envelope };
  }
  const latest = wire.reports.response.items[0]?.['latest'] as Record<string, unknown>;
  const occurrence = (sequence: number, data: unknown) => ({
    ...latest,
    ingestionSequence: String(sequence),
    observationRef: `occ-${sequence}`,
    data,
  });

  it('delivers valid reports and faults before an invalid one reaches any consumer', async () => {
    const { handle, hub, envelope } = await subscribe((c) => c.subscribeTypedReports({ streams: [RIG] }, report));
    const seen: string[] = [];
    handle.onBatch((b) => seen.push(...b.observations.map((o) => o.data.counter)));
    const iterated: string[] = [];
    const iteration = (async () => {
      for await (const b of handle) iterated.push(...b.observations.map((o) => o.data.counter));
    })();
    const boundary = { ...envelope, boundarySequence: '2' };
    hub.emit('Snapshot', { ...boundary, states: [{ ...RIG, latest }] });
    hub.emit('SnapshotComplete', boundary);
    expect((await handle.snapshot)[0]?.latest?.data.counter).toBe('9223372036854775807');

    hub.emit('ReportBatch', { ...envelope, batchSequence: '1', observations: [occurrence(3, latest['data'])] });
    hub.emit('ReportBatch', {
      ...envelope,
      batchSequence: '2',
      observations: [occurrence(4, latest['data']), occurrence(5, { counter: 'no other fields' })],
    });

    await expect(iteration).rejects.toBeInstanceOf(MoavValidationError);
    expect(seen).toEqual(['9223372036854775807']);
    expect(iterated).toEqual(seen);
    expect(handle.state).toBe('faulted');
  });

  it('faults on a report from an unverified revision with the same version', async () => {
    const { handle, hub, envelope } = await subscribe((c) => c.subscribeTypedReports({ streams: [RIG] }, report));
    const boundary = { ...envelope, boundarySequence: '2' };
    hub.emit('Snapshot', { ...boundary, states: [{ ...RIG, latest: { ...latest, catalogRevision: 'previous' } }] });
    hub.emit('SnapshotComplete', boundary);
    await expect(handle.snapshot).rejects.toBeInstanceOf(MoavValidationError);
  });

  it('rejects an invalid snapshot', async () => {
    const { handle, hub, envelope } = await subscribe((c) => c.subscribeTypedReports({ streams: [RIG] }, report));
    hub.emit('Snapshot', { ...envelope, boundarySequence: '2', states: [{ ...RIG, latest: occurrence(2, {}) }] });
    await expect(handle.snapshot).rejects.toBeInstanceOf(MoavValidationError);
  });

  it.each(parity.validity)('rejects %s with %s validity before the runtime guard', async (field, validity) => {
    const state = wire.signals.response.items.find((i) => i['signalId'] === RATIO.signalId);
    if (!state) throw new Error('missing ratio fixture');
    const signal = { ...state, [field]: { ...(state['lastValid'] as object), validity } };
    let calls = 0;
    const contract = {
      ...ratio,
      validate: (value: unknown): value is number => {
        calls++;
        return typeof value === 'number';
      },
    };
    const { client } = setup({ signal });
    await expect(client.readSignal(RATIO, contract)).rejects.toBeInstanceOf(MoavValidationError);
    const { handle, hub, envelope } = await subscribe((c) => c.subscribeTypedSignals({ streams: [RATIO] }, contract));
    const boundary = { ...envelope, boundarySequence: '2' };
    hub.emit('Snapshot', { ...boundary, states: [signal] });
    hub.emit('SnapshotComplete', boundary);
    await expect(handle.snapshot).rejects.toBeInstanceOf(MoavValidationError);
    expect(calls).toBe(0);
  });

  it('verifies typed signal values and replacement selections', async () => {
    const { handle, hub, envelope } = await subscribe((c) => c.subscribeTypedSignals({ streams: [RATIO] }, ratio));
    const state = wire.signals.response.items.find((i) => i['signalId'] === 'parity.ratio') as {
      lastValid: Record<string, unknown>;
    };
    const boundary = { ...envelope, boundarySequence: '2' };
    hub.emit('Snapshot', { ...boundary, states: [state] });
    hub.emit('SnapshotComplete', boundary);
    expect((await handle.snapshot)[0]?.lastValid?.value).toBe(0.5);
    await expect(handle.update({ streams: [{ ...RATIO, signalId: 'parity.note' }] })).rejects.toBeInstanceOf(
      MoavValidationError,
    );
    expect(hub.invocations.filter((i) => i.method === 'UpdateSignalSubscription')).toHaveLength(0);

    hub.emit('SignalBatch', {
      ...envelope,
      batchSequence: '1',
      observations: [{ ...state.lastValid, ingestionSequence: '3', catalogRevision: 'unverified' }],
    });
    expect((await handle.closed).error).toBeInstanceOf(MoavValidationError);
  });

  it('refuses mismatched streams before subscribing', async () => {
    const { client, hubs } = setup();
    await client.connect();
    await expect(
      client.subscribeTypedSignals({ streams: [RATIO] }, { ...ratio, valueType: 'int32' }),
    ).rejects.toBeInstanceOf(MoavValidationError);
    await expect(
      client.subscribeTypedReports({ streams: [RIG] }, { ...report, schemaVersion: 2 }),
    ).rejects.toBeInstanceOf(MoavValidationError);
    expect(hubs[0]?.invocations).toEqual([]);
  });
});

describe('catalog resolution', () => {
  it('resolves selectors into explicit stream keys', async () => {
    const { client } = setup();
    expect(await client.resolveReports({ categoryPath: ['Parity'], tags: ['sample'] })).toEqual([
      RIG,
      { ...RIG, entityId: 'rig-2' },
    ]);
    expect(await client.resolveSignals({ search: 'RATIO', entityId: 'rig-1' })).toEqual([RATIO]);
    expect(await client.resolveSignals({ providerId: 'nobody' })).toEqual([]);
  });
});
