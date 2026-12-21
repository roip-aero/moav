import { expect, it, onTestFinished, vi } from 'vitest';
import { CommunicationClient, MoavCompatibilityError } from '../src/index.js';
import {
  ack,
  batch,
  byPath,
  catalogOf,
  FakeFetch,
  hubFactory,
  json,
  KEY,
  snapshotChunk,
  systemInfo,
  tick,
} from './helpers/fakes.js';

function setup(catalog: unknown) {
  const { gatewaySessionId, states } = snapshotChunk('example', 10);
  const fake = new FakeFetch().respond(
    byPath({
      'system/info': json(systemInfo()),
      catalog: json(catalog),
      'current/signals/query': json({ gatewaySessionId, catalogRevision: 'rev-2', items: states }),
    }),
  );
  const { factory, hubs } = hubFactory((hub) => {
    hub.onInvoke = async (_, method, args) =>
      method === 'Unsubscribe' ? true : ack((args[0] as { subscriptionId: string }).subscriptionId);
  });
  const client = new CommunicationClient({
    baseUrl: 'http://gateway.test',
    fetch: fake.fetch,
    hubConnectionFactory: factory,
  });
  return { client, hubs };
}

it('returns undelivered callback batches to a waiting iterator in arrival order', async () => {
  const { client, hubs } = setup(catalogOf([{ id: KEY.signalId, valueType: 'int32' }]));
  onTestFinished(() => client.dispose());
  await client.connect();
  const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
  const send = (n: number) => hubs[0]?.emit('SignalBatch', batch(handle.subscriptionId, n, n));
  send(1);
  const callback = vi.fn();
  const remove = handle.onBatch(callback);
  const iterator = handle[Symbol.asyncIterator]();
  const first = iterator.next();
  remove();
  await tick();
  expect(callback).not.toHaveBeenCalled();
  expect(handle.bufferedBatches).toBe(0);
  expect((await first).value).toEqual(batch(handle.subscriptionId, 1, 1));
  const second = iterator.next();
  send(2);
  expect((await second).value).toEqual(batch(handle.subscriptionId, 2, 2));
});

it.each(['getCatalog', 'queryCurrentSignals', 'subscribeSignals'] as const)(
  '%s rejects a v2 catalog before checking required v1 fields',
  async (method) => {
    const { client } = setup({ apiVersion: '2.0', revision: 'rev-2' });
    onTestFinished(() => client.dispose());
    await client.connect();
    const calls = {
      getCatalog: () => client.getCatalog(),
      queryCurrentSignals: () => client.queryCurrentSignals([KEY]),
      subscribeSignals: () => client.subscribeSignals({ streams: [KEY] }),
    };
    await expect(calls[method]()).rejects.toBeInstanceOf(MoavCompatibilityError);
  },
);
