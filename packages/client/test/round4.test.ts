// Regression tests for the T-09 round-4 review blockers: value representations by descriptor, pre-acknowledgement
// staging, nested observation identity, and catalog API compatibility. (Precision is covered in protocol.test.ts.)
import { readFileSync } from 'node:fs';
import { afterEach, describe, expect, it } from 'vitest';
import {
  CommunicationClient,
  isDecimalString,
  isUint64String,
  MoavCompatibilityError,
  MoavProtocolError,
  MoavSubscriptionError,
} from '../src/index.js';
import type { CurrentSignalState, SignalObservation, SignalSubscription, SnapshotChunk } from '../src/index.js';
import {
  ack,
  batch,
  byPath,
  catalogOf,
  FakeFetch,
  hubFactory,
  json,
  KEY,
  observation,
  snapshotChunk,
  snapshotComplete,
  systemInfo,
  tick,
} from './helpers/fakes.js';
import type { FakeHub } from './helpers/fakes.js';

const clients: CommunicationClient[] = [];

afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose().catch(() => undefined)));
});

const requestedId = (args: unknown[]): string => (args[0] as { subscriptionId: string }).subscriptionId;

const unsubscribes = (hub: FakeHub): unknown[] =>
  hub.invocations.filter((i) => i.method === 'Unsubscribe').map((i) => i.args[0]);

/** Raw value marker: JSON.stringify output has `"<<raw>>"` replaced by literal JSON text. */
const RAW = '"<<raw>>"';

function currentStateBody(value: unknown, raw?: string): string {
  const state: CurrentSignalState = {
    providerId: KEY.providerId,
    entityId: KEY.entityId,
    signalId: KEY.signalId,
    latest: observation(1, raw === undefined ? value : '<<raw>>'),
    freshness: 'fresh',
    evaluatedAt: '2026-01-01T10:00:01.0000000Z',
  };
  const text = JSON.stringify({ gatewaySessionId: 'session-1', catalogRevision: 'rev-1', items: [state] });
  return raw === undefined ? text : text.replace(RAW, raw);
}

function restClient(valueType: string, body: string, enumValues?: string[], revision = 'rev-1', apiVersion = '1.0') {
  const fake = new FakeFetch().respond(
    byPath({
      catalog: json(
        catalogOf([{ id: KEY.signalId, valueType, ...(enumValues ? { enumValues } : {}) }], apiVersion, revision),
      ),
      'current/signals/query': () =>
        new Response(body, { status: 200, headers: { 'Content-Type': 'application/json' } }),
    }),
  );
  const client = new CommunicationClient({ baseUrl: 'http://gateway.test', fetch: fake.fetch });
  clients.push(client);
  return { client, fake };
}

type Case = [valueType: string, value: unknown, raw?: string];

// SignalValueValidator.IsValid checks the JSON kind and invariant syntax without converting to System.Decimal.
const decimals = JSON.parse(readFileSync(new URL('./fixtures/decimal.json', import.meta.url), 'utf8')) as {
  accepted: string[];
  rejected: unknown[];
};
const VALID: Case[] = [
  ...decimals.accepted.map((value): Case => ['decimal', value]),
  ['int64', '9223372036854775807'],
  ['int64', '-5'],
  ['uint64', '18446744073709551615'],
  ['uint64', '0'],
  ['float32', undefined, '3.4028235e38'],
  ['int32', 7],
  ['int32', -2147483648],
  ['uint32', 4294967295],
  ['float32', 1.5],
  ['float32', undefined, '3.4e38'],
  ['float64', -17.25],
  ['float64', undefined, '1e300'],
  ['float64', undefined, '0.10000000000000000555'],
  ['boolean', true],
  ['string', 'text'],
  ['enum', 'idle'],
  ['timestamp', '2024-02-29T23:59:59.1234567Z'],
  ['array', [1, 'a']],
  ['object', { a: 1 }],
];

const INVALID: Case[] = [
  ...decimals.rejected.map((value): Case => ['decimal', value]),
  ['int64', 42],
  ['int64', undefined, '9007199254740993'],
  ['int64', '007'],
  ['int64', '9223372036854775808'],
  ['int64', '1.5'],
  ['uint64', '-1'],
  ['uint64', '18446744073709551616'],
  ['uint64', 5],
  ['int32', '7'],
  ['int32', 2147483648],
  ['int32', 1.5],
  ['int32', undefined, '9007199254740993'],
  ['uint32', -1],
  ['float32', undefined, '1e39'],
  ['float32', '1.5'],
  ['float64', '1.5'],
  ['float64', true],
  ['boolean', 'true'],
  ['boolean', 1],
  ['string', 5],
  ['enum', 'off'],
  ['enum', 1],
  ['timestamp', '2026-13-01T00:00:00Z'],
  ['array', { a: 1 }],
  ['object', [1]],
  ['object', undefined, '9007199254740993'],
];

const ENUM = ['idle', 'busy'];

describe('value representations by descriptor (round 4, blocker 2)', () => {
  it.each(VALID)('accepts a %s value %j (raw %s) in current state', async (valueType, value, raw) => {
    const { client } = restClient(valueType, currentStateBody(value, raw), valueType === 'enum' ? ENUM : undefined);
    const result = await client.queryCurrentSignals([KEY]);
    expect(result.items).toHaveLength(1);
    if (valueType === 'decimal') expect(result.items[0]?.latest?.value).toBe(value);
    expect(client.unverifiedObservations).toBe(0);
  });

  it.each(INVALID)('rejects a %s value %j (raw %s) in current state', async (valueType, value, raw) => {
    const { client } = restClient(valueType, currentStateBody(value, raw), valueType === 'enum' ? ENUM : undefined);
    const error = await client.queryCurrentSignals([KEY]).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavProtocolError);
    expect((error as MoavProtocolError).path).toBe('$.items[0].latest.value');
  });

  it('validates structurally only, and counts, when the catalog revision differs', async () => {
    const { client } = restClient('int64', currentStateBody(42), undefined, 'rev-2');
    await expect(client.queryCurrentSignals([KEY])).resolves.toBeDefined();
    expect(client.unverifiedObservations).toBe(1);
  });

  it('validates structurally only, and counts, when the signal is not in the catalog', async () => {
    const { client } = restClient('int64', currentStateBody(42));
    const other = { ...KEY, signalId: 'test.other' };
    const body = currentStateBody(42).replaceAll('"test.level"', '"test.other"');
    const { client: c2 } = restClient('int64', body);
    await expect(c2.queryCurrentSignals([other])).resolves.toBeDefined();
    expect(c2.unverifiedObservations).toBe(1);
    expect(client.unverifiedObservations).toBe(0);
  });

  it('fetches the catalog lazily once and reuses it', async () => {
    const { client, fake } = restClient('int64', currentStateBody('5'));
    await client.queryCurrentSignals([KEY]);
    await client.queryCurrentSignals([KEY]);
    expect(fake.requests.filter((r) => r.url.endsWith('/catalog'))).toHaveLength(1);
  });

  it('rejects the query when the lazily fetched catalog is incompatible', async () => {
    const { client } = restClient('int64', currentStateBody('5'), undefined, 'rev-1', '2.0');
    await expect(client.queryCurrentSignals([KEY])).rejects.toBeInstanceOf(MoavCompatibilityError);
  });

  it('exposes the text checks', () => {
    expect(isUint64String('18446744073709551615')).toBe(true);
    expect(isUint64String('18446744073709551616')).toBe(false);
    expect(isDecimalString('1.50')).toBe(true);
    expect(isDecimalString('.5')).toBe(false);
    expect(isDecimalString('01.5')).toBe(false);
  });
});

/** A connected client whose catalog declares KEY's signal with `valueType`. */
async function hubClient(valueType: string, configure?: (hub: FakeHub) => void) {
  const fake = new FakeFetch().respond(
    byPath({
      'system/info': json(systemInfo()),
      catalog: json(catalogOf([{ id: KEY.signalId, valueType }])),
    }),
  );
  const { factory, hubs } = hubFactory(
    configure ??
      ((hub) => {
        hub.onInvoke = (_h, method, args) =>
          method === 'Unsubscribe' ? Promise.resolve(true) : Promise.resolve(ack(requestedId(args)));
      }),
  );
  const client = new CommunicationClient({
    baseUrl: 'http://gateway.test',
    fetch: fake.fetch,
    hubConnectionFactory: factory,
  });
  clients.push(client);
  await client.connect();
  return { client, hub: () => hubs[0] as FakeHub, fake };
}

const withLatest = (chunk: SnapshotChunk, latest: SignalObservation): SnapshotChunk => ({
  ...chunk,
  states: chunk.states.map((s) => ({ ...s, latest, lastValid: latest })),
});

describe('value representations in snapshots and live batches (round 4, blocker 2)', () => {
  it('delivers a valid int64 string in a snapshot and a batch', async () => {
    const { client, hub } = await hubClient('int64');
    const handle = await client.subscribeSignals({ streams: [KEY] });
    hub().emit(
      'Snapshot',
      withLatest(snapshotChunk(handle.subscriptionId, '1'), observation(10, '9223372036854775807')),
    );
    hub().emit('SnapshotComplete', snapshotComplete(handle.subscriptionId));
    hub().emit('SignalBatch', { ...batch(handle.subscriptionId, 1), observations: [observation(11, '-1')] });
    expect(await handle.snapshot).toHaveLength(1);
    expect(handle.state).toBe('live');
    expect(handle.bufferedBatches).toBe(1);
    expect(handle.unverifiedObservations).toBe(0);
  });

  it('faults the subscription (and releases it) on a numeric int64 in a snapshot', async () => {
    const { client, hub } = await hubClient('int64');
    const handle = await client.subscribeSignals({ streams: [KEY] });
    hub().emit('Snapshot', withLatest(snapshotChunk(handle.subscriptionId, 1), observation(10, 42)));
    expect(handle.state).toBe('faulted');
    const closed = await handle.closed;
    expect(closed.error).toBeInstanceOf(MoavProtocolError);
    expect((closed.error as MoavProtocolError).path).toBe('$.states[0].latest.value');
    await expect(handle.snapshot).rejects.toBeInstanceOf(MoavProtocolError);
    await tick();
    expect(unsubscribes(hub())).toEqual([handle.subscriptionId]);
  });

  it('faults the subscription on a numeric int64 in a live batch and does not deliver it', async () => {
    const { client, hub } = await hubClient('int64');
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const received: unknown[] = [];
    handle.onBatch((b) => received.push(b));
    hub().emit('SignalBatch', { ...batch(handle.subscriptionId, 1), observations: [observation(11, 42)] });
    await tick();
    expect(received).toEqual([]);
    expect(handle.state).toBe('faulted');
    expect(((await handle.closed).error as MoavProtocolError).path).toBe('$.observations[0].value');
  });

  it('counts observations without a descriptor and keeps delivering them', async () => {
    const { client, hub } = await hubClient('int64');
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const other = { ...observation(11, 42), catalogRevision: 'rev-2' };
    hub().emit('SignalBatch', { ...batch(handle.subscriptionId, 1), observations: [other] });
    expect(handle.state).toBe('live');
    expect(handle.unverifiedObservations).toBe(1);
    expect(client.unverifiedObservations).toBe(1);
  });
});

describe('descriptor cache follows the catalog revision (round 4, extra)', () => {
  it('refetches descriptors after a reconnect reports another catalog revision', async () => {
    let revision = 'rev-1';
    const fake = new FakeFetch().respond(
      byPath({
        'system/info': () => json({ ...systemInfo(), catalogRevision: revision })(undefined as never),
        catalog: () => json(catalogOf([{ id: KEY.signalId, valueType: 'int64' }], '1.0', revision))(undefined as never),
      }),
    );
    const { factory, hubs } = hubFactory((hub) => {
      hub.onInvoke = (_h, method, args) =>
        method === 'Unsubscribe' ? Promise.resolve(true) : Promise.resolve(ack(requestedId(args)));
    });
    const client = new CommunicationClient({
      baseUrl: 'http://gateway.test',
      fetch: fake.fetch,
      hubConnectionFactory: factory,
    });
    clients.push(client);
    await client.connect();
    await client.subscribeSignals({ streams: [KEY] });
    revision = 'rev-2';
    const hub = hubs[0] as FakeHub;
    hub.simulateReconnecting();
    hub.simulateReconnected();
    await client.connect();
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    expect(fake.requests.filter((r) => r.url.endsWith('/catalog'))).toHaveLength(2);
    hub.emit('SignalBatch', {
      ...batch(handle.subscriptionId, 1),
      observations: [{ ...observation(1, 5), catalogRevision: 'rev-2' }],
    });
    // Validated against the rev-2 descriptor (int64 must be a string), not skipped as unknown.
    expect(handle.state).toBe('faulted');
    expect(handle.unverifiedObservations).toBe(0);
  });
});

describe('pre-acknowledgement staging (round 4, blocker 3)', () => {
  function staging(emit: (hub: FakeHub, id: string) => void) {
    return (hub: FakeHub): void => {
      hub.onInvoke = (self, method, args) => {
        if (method === 'Unsubscribe') {
          return Promise.resolve(true);
        }
        const id = requestedId(args);
        emit(self, id);
        return Promise.resolve(ack(id));
      };
    };
  }

  const validThenStale = staging((hub, id) => {
    hub.emit('SignalBatch', batch(id, 1, 1));
    hub.emit('SignalBatch', { ...batch(id, 7, 7), generation: '0' });
  });

  it('dropOldest, capacity 1: a stale staged batch neither displaces the valid one nor counts as dropped', async () => {
    const { client } = await hubClient('int32', validThenStale);
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, bufferCapacity: 1 });
    expect(handle.bufferedBatches).toBe(1);
    expect(handle.droppedBatches).toBe(0);
    expect(handle.staleEnvelopes).toBe(1);
    const received: string[] = [];
    handle.onBatch((b) => received.push(b.batchSequence));
    await tick();
    expect(received).toEqual(['1']);
  });

  it('fault, capacity 1: a stale staged batch does not fault the subscription', async () => {
    const { client, hub } = await hubClient('int32', validThenStale);
    const handle = await client.subscribeSignals({
      streams: [KEY],
      includeSnapshot: false,
      bufferCapacity: 1,
      overflowPolicy: 'fault',
    });
    expect(handle.state).toBe('live');
    expect(handle.bufferedBatches).toBe(1);
    expect(unsubscribes(hub())).toEqual([]);
  });

  it('fault, capacity 1: two matching staged batches overflow on activation and are released once', async () => {
    const { client, hub } = await hubClient(
      'int32',
      staging((h, id) => {
        h.emit('SignalBatch', batch(id, 1, 1));
        h.emit('SignalBatch', batch(id, 2, 2));
      }),
    );
    const error = await client
      .subscribeSignals({ streams: [KEY], includeSnapshot: false, bufferCapacity: 1, overflowPolicy: 'fault' })
      .catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavSubscriptionError);
    expect((error as MoavSubscriptionError).code).toBe('BUFFER_OVERFLOW');
    await tick();
    expect(unsubscribes(hub())).toHaveLength(1);
  });

  it('dropOldest, capacity 1: two matching staged batches keep the newest', async () => {
    const { client } = await hubClient(
      'int32',
      staging((h, id) => {
        h.emit('SignalBatch', batch(id, 1, 1));
        h.emit('SignalBatch', batch(id, 2, 2));
      }),
    );
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false, bufferCapacity: 1 });
    expect(handle.droppedBatches).toBe(1);
    const iterator = handle[Symbol.asyncIterator]();
    expect((await iterator.next()).value?.batchSequence).toBe('2');
  });

  it('bounds the staging buffer: a flood before the acknowledgement faults with BUFFER_OVERFLOW', async () => {
    const { client, hub } = await hubClient(
      'int32',
      staging((h, id) => {
        for (let i = 0; i < 1100; i++) {
          h.emit('SignalBatch', { ...batch(id, i, 1), generation: '0' });
        }
      }),
    );
    const error = await client
      .subscribeSignals({ streams: [KEY], includeSnapshot: false, bufferCapacity: 1 })
      .catch((e: unknown) => e);
    expect((error as MoavSubscriptionError).code).toBe('BUFFER_OVERFLOW');
    await tick();
    expect(unsubscribes(hub())).toHaveLength(1);
  });
});

describe('nested observation identity (round 4, blocker 4)', () => {
  async function live(includeSnapshot = false): Promise<{ handle: SignalSubscription; hub: FakeHub }> {
    const { client, hub } = await hubClient('int32');
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot });
    return { handle, hub: hub() };
  }

  async function expectViolation(handle: SignalSubscription, hub: FakeHub, path: string): Promise<void> {
    expect(handle.state).toBe('faulted');
    const { error } = await handle.closed;
    expect(error).toBeInstanceOf(MoavProtocolError);
    expect((error as MoavProtocolError).path).toBe(path);
    await tick();
    expect(unsubscribes(hub)).toEqual([handle.subscriptionId]);
  }

  it('faults on a batch observation from another gateway session', async () => {
    const { handle, hub } = await live();
    hub.emit('SignalBatch', {
      ...batch(handle.subscriptionId, 1),
      observations: [{ ...observation(1), gatewaySessionId: 'gw' }],
    });
    await expectViolation(handle, hub, '$.observations[0].gatewaySessionId');
  });

  it('faults on a batch observation for a stream that was not requested', async () => {
    const { handle, hub } = await live();
    hub.emit('SignalBatch', {
      ...batch(handle.subscriptionId, 1),
      observations: [observation(1), { ...observation(2), signalId: 'test.other' }],
    });
    await expectViolation(handle, hub, '$.observations[1]');
  });

  it('faults on an entity-less observation for an entity-scoped request', async () => {
    const { handle, hub } = await live();
    const noEntity: Record<string, unknown> = { ...observation(1) };
    delete noEntity['entityId'];
    hub.emit('SignalBatch', { ...batch(handle.subscriptionId, 1), observations: [noEntity] });
    await expectViolation(handle, hub, '$.observations[0]');
  });

  it('faults on a snapshot state for a stream that was not requested', async () => {
    const { handle, hub } = await live(true);
    const chunk = snapshotChunk(handle.subscriptionId, 1);
    hub.emit('Snapshot', { ...chunk, states: chunk.states.map((s) => ({ ...s, signalId: 'test.other' })) });
    await expectViolation(handle, hub, '$.states[0]');
  });

  it('faults on a snapshot latest observation that belongs to another stream than its state', async () => {
    const { handle, hub } = await live(true);
    hub.emit(
      'Snapshot',
      withLatest(snapshotChunk(handle.subscriptionId, 1), { ...observation(10, 1), entityId: 'e-2' }),
    );
    await expectViolation(handle, hub, '$.states[0].latest');
  });

  it('faults on a snapshot lastValid observation from another gateway session', async () => {
    const { handle, hub } = await live(true);
    const chunk = snapshotChunk(handle.subscriptionId, 1);
    hub.emit('Snapshot', {
      ...chunk,
      states: chunk.states.map((s) => ({ ...s, lastValid: { ...observation(10, 1), gatewaySessionId: 'gw' } })),
    });
    await expectViolation(handle, hub, '$.states[0].lastValid.gatewaySessionId');
  });

  it('rejects a current-state answer for a stream that was not requested', async () => {
    const body = currentStateBody('5');
    const { client } = restClient('int64', body);
    const error = await client.queryCurrentSignals([{ ...KEY, signalId: 'test.other' }]).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavProtocolError);
    expect((error as MoavProtocolError).path).toBe('$.items[0]');
  });

  it('rejects a current-state observation that belongs to another stream than its state', async () => {
    const body = currentStateBody('5').replace(
      '"entityId":"e-1","signalId":"test.level","reportId"',
      '"entityId":"e-9","signalId":"test.level","reportId"',
    );
    const { client } = restClient('int64', body);
    const error = await client.queryCurrentSignals([KEY]).catch((e: unknown) => e);
    expect((error as MoavProtocolError).path).toBe('$.items[0].latest');
  });
});

describe('catalog API compatibility (round 4, blocker 5)', () => {
  it('rejects an incompatible catalog over REST only, and caches nothing', async () => {
    const fake = new FakeFetch().respond(
      json(catalogOf([{ id: KEY.signalId, valueType: 'int64' }], '2.0'), 200, { ETag: '"v2"' }),
    );
    const client = new CommunicationClient({ baseUrl: 'http://gateway.test', fetch: fake.fetch });
    clients.push(client);
    const error = await client.getCatalog().catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavCompatibilityError);
    await expect(client.getCatalog()).rejects.toBeInstanceOf(MoavCompatibilityError);
    // Nothing was cached: the second request carries no If-None-Match.
    expect(fake.requests).toHaveLength(2);
    expect(fake.requests[1]?.headers['if-none-match'] ?? fake.requests[1]?.headers['If-None-Match']).toBeUndefined();
    expect(client.connectionState).toBe('disconnected');
  });

  it('accepts a compatible minor version', async () => {
    const fake = new FakeFetch().respond(json(catalogOf([], '1.7')));
    const client = new CommunicationClient({ baseUrl: 'http://gateway.test', fetch: fake.fetch });
    clients.push(client);
    await expect(client.getCatalog()).resolves.toMatchObject({ apiVersion: '1.7' });
  });
});

it('preserves lossless finite catalog bounds', async () => {
  const body = JSON.stringify(catalogOf([{ id: KEY.signalId, valueType: 'int32' }])).replace(
    '"valueType"',
    '"expectedRange":{"maximum":1e19},"valueType"',
  );
  const fake = new FakeFetch().respond(() => new Response(body));
  const client = new CommunicationClient({ baseUrl: 'http://gateway.test', fetch: fake.fetch });
  clients.push(client);
  expect(String((await client.getCatalog()).signals[0]?.expectedRange?.maximum)).toBe('1e19');
});
