import { NullLogger, type InvocationMessage } from '@microsoft/signalr';
import { expect, it, vi } from 'vitest';
import {
  CommunicationClient,
  MoavProtocolError,
  MoavDisposedError,
  MoavConnectionError,
  LosslessJsonHubProtocol,
} from '../src/index.js';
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
} from './helpers/fakes.js';
const baseUrl = 'http://gateway.test';
const second = { ...KEY, entityId: 'e-2' };
const catalog = (valueType = 'int32', revision = 'rev-1') =>
  catalogOf([{ id: KEY.signalId, valueType }], '1.0', revision);
const current = (items: readonly unknown[]) => ({ gatewaySessionId: 'session-1', catalogRevision: 'rev-1', items });
const state = { ...KEY, freshness: 'fresh', evaluatedAt: '2026-01-01T10:00:01Z' };
function rest(items: readonly unknown[]) {
  const fake = new FakeFetch().respond(
    byPath({ 'current/signals/query': json(current(items)), catalog: json(catalog()) }),
  );
  return new CommunicationClient({ baseUrl, fetch: fake.fetch });
}
it.each([[], [state], [state, state], [state, { ...state, entityId: 'e-3' }]].map((items) => ({ items })))(
  'rejects incomplete or substituted current states %#',
  async ({ items }) => {
    await expect(rest(items).queryCurrentSignals([KEY, second])).rejects.toBeInstanceOf(MoavProtocolError);
  },
);
it('checks multiplicity against the original selection even if edited during fetch', async () => {
  const keys = [KEY, KEY];
  const pending = rest([state, state]).queryCurrentSignals(keys);
  keys.splice(0);
  await expect(pending).resolves.toEqual(current([state, state]));
});
it.each(['abort', 'dispose'])('stops inside a fetched page on %s', async (mode) => {
  const items = ['a', 'b'].map((id) => ({ providerId: 'p.x', id, displayName: id }));
  const fake = new FakeFetch().respond(json({ items, hasMore: false, revision: 'r' }));
  const client = new CommunicationClient({ baseUrl, fetch: fake.fetch });
  const controller = new AbortController();
  const iterator = client.entities({ signal: controller.signal });
  expect((await iterator.next()).value).toEqual(items[0]);
  if (mode === 'abort') controller.abort();
  else await client.dispose();
  await expect(iterator.next()).rejects.toBeInstanceOf(mode === 'abort' ? DOMException : MoavDisposedError);
});

async function connected(
  fake = new FakeFetch().respond(byPath({ 'system/info': json(systemInfo()), catalog: json(catalog()) })),
) {
  const { factory, hubs } = hubFactory((hub) => {
    hub.onInvoke = (self, method) =>
      Promise.resolve(method === 'Unsubscribe' ? true : ack(self.wireId(self.subscribeRequests().length - 1)));
  });
  const client = new CommunicationClient({ baseUrl, fetch: fake.fetch, hubConnectionFactory: factory });
  await client.connect();
  const hub = hubs[0];
  if (!hub) throw new Error('Expected a connected hub');
  return { client, hub };
}
const options = { subscriptionId: 'repeat', streams: [KEY] };
it('shares disposal and retries an unconfirmed stop without reopening', async () => {
  const { client, hub } = await connected();
  hub.stopError = new Error('busy');
  const first = client.dispose();
  expect(client.dispose()).toBe(first);
  await expect(first).rejects.toBeInstanceOf(MoavConnectionError);
  hub.stopError = undefined;
  await expect(client.connect()).rejects.toBeInstanceOf(MoavDisposedError);
  const retry = client.dispose();
  await retry;
  expect(client.dispose()).toBe(retry);
  expect(hub.stopCount).toBe(2);
  expect(hub.state).toBe('Disconnected');
});

it('releases a reservation after synchronous invocation failure', async () => {
  const { client, hub } = await connected();
  const invoke = hub.onInvoke;
  hub.onInvoke = () => {
    throw new Error('transport failed');
  };
  await expect(client.subscribeSignals(options)).rejects.toMatchObject({ code: 'SUBSCRIPTION_FAILED' });
  expect(client.activeSubscriptionCount).toBe(0);
  hub.onInvoke = invoke;
  await client.subscribeSignals(options);
  expect(hub.wireId(1)).not.toBe(hub.wireId());
  await client.dispose();
});
it('retires a connection when cancellation gets neither event nor confirmation', async () => {
  const { client, hub } = await connected();
  const controller = new AbortController();
  vi.useFakeTimers();
  try {
    hub.onInvoke = () => {
      controller.abort();
      return new Promise(() => undefined);
    };
    await expect(client.subscribeSignals({ ...options, signal: controller.signal })).rejects.toMatchObject({
      name: 'AbortError',
    });
    await vi.advanceTimersByTimeAsync(30000);
    expect(hub.state).toBe('Disconnected');
    await client.connect();
    await client.subscribeSignals(options);
  } finally {
    vi.useRealTimers();
    await client.dispose();
  }
});

it.each(['revision', 'deployment', 'epoch'])('ignores a delayed catalog after a new %s', async (change) => {
  let info = systemInfo();
  let answer!: (response: Response) => void;
  const delayed = new Promise<Response>((resolve) => {
    answer = resolve;
  });
  let calls = 0;
  const fake = new FakeFetch().respond(
    byPath({
      'system/info': () => new Response(JSON.stringify(info)),
      catalog: () =>
        ++calls === 1
          ? delayed
          : new Response(
              JSON.stringify({
                ...(catalog('boolean', info.catalogRevision) as object),
                adapterInstanceId: info.adapterInstanceId,
              }),
            ),
    }),
  );
  const { client, hub } = await connected(fake);
  const pending = client.getCatalog();
  info = {
    ...info,
    catalogRevision: change === 'revision' ? 'rev-2' : 'rev-1',
    adapterInstanceId: change === 'deployment' ? 'adapter-2' : 'adapter-1',
  };
  hub.simulateReconnecting();
  hub.simulateReconnected();
  await client.connect();
  answer(new Response(JSON.stringify(catalog())));
  await pending;
  const handle = await client.subscribeSignals({ ...options, includeSnapshot: false });
  hub.emit('SignalBatch', {
    ...batch(hub.wireId(), 1),
    observations: [{ ...observation(1), catalogRevision: info.catalogRevision }],
  });
  expect(handle.state).toBe('faulted');
  expect(calls).toBe(2);
  await client.dispose();
});

for (const valueType of ['int32', 'uint32']) {
  it.each(['3.0', '1e2'])('rejects ' + valueType + ' token %s over REST and SignalR', async (token) => {
    const raw = (body: unknown) => JSON.stringify(body).replace('"value":123', '"value":' + token);
    const item = { ...state, latest: observation(1, 123) };
    const fake = new FakeFetch().respond(
      byPath({
        'system/info': json(systemInfo()),
        catalog: json(catalog(valueType)),
        'current/signals/query': () =>
          new Response(raw(current([item])), { headers: { 'Content-Type': 'application/json' } }),
      }),
    );
    const { client, hub } = await connected(fake);
    const handle = await client.subscribeSignals({ ...options, includeSnapshot: false });
    const frame = raw({ type: 1, target: 'SignalBatch', arguments: [batch(hub.wireId(), 1, 123)] }) + '\u001e';
    const message = new LosslessJsonHubProtocol().parseMessages(frame, NullLogger.instance)[0] as InvocationMessage;
    hub.emit('SignalBatch', message.arguments[0]);
    expect.soft(handle.state).toBe('faulted');
    await expect(client.queryCurrentSignals([KEY])).rejects.toBeInstanceOf(MoavProtocolError);
    await client.dispose();
  });
}

it('combines distinct snapshot chunks in arrival order after an incomplete attempt closes', async () => {
  const { client, hub } = await connected();
  const subscribe = () => client.subscribeSignals({ ...options, streams: [KEY, second] });
  const first = await subscribe();
  hub.emit('Snapshot', snapshotChunk(hub.wireId(), 1));
  await first.unsubscribe();
  await expect(first.snapshot).rejects.toThrow();
  const next = await subscribe();
  const id = hub.wireId(1);
  hub.emit('SnapshotComplete', snapshotComplete(hub.wireId()));
  hub.emit('Snapshot', { ...snapshotChunk(id, 2), states: [{ ...state, ...second }] });
  hub.emit('Snapshot', snapshotChunk(id, 3));
  hub.emit('SnapshotComplete', snapshotComplete(id));
  expect((await next.snapshot).map((s) => s.entityId)).toEqual([second.entityId, KEY.entityId]);
  await client.dispose();
});

it('reuses matching descriptors fetched before a current query', async () => {
  const fake = new FakeFetch().respond(json(catalog()), json(current([state])));
  const client = new CommunicationClient({ baseUrl, fetch: fake.fetch });
  await client.getCatalog();
  await client.queryCurrentSignals([KEY]);
  expect(fake.requests).toHaveLength(2);
});
