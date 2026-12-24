import { describe, expect, it } from 'vitest';
import {
  CommunicationClient,
  JitteredRetryPolicy,
  MIN_CONNECTION_LIMIT_DELAY_MS,
  MoavConnectionError,
  MoavConnectionLimitError,
} from '../src/index.js';
import type { HubConnectionFactoryOptions } from '../src/index.js';
import { byPath, FakeFetch, FakeHub, json, systemInfo, tick } from './helpers/fakes.js';
import { startGateway } from './helpers/gateway.js';

const HUB_REFUSAL = new Error(
  'Server returned an error on close: Connection closed with an error. HubException: CONNECTION_LIMIT_EXCEEDED: full',
);
const NEGOTIATE_REFUSAL = new Error(
  "Failed to complete negotiation with the server: Error: Too Many Requests: Status code '429'",
);

function harness(configure: (hub: FakeHub) => void = () => undefined) {
  const hubs: FakeHub[] = [];
  const options: HubConnectionFactoryOptions[] = [];
  const client = new CommunicationClient({
    baseUrl: 'http://gateway.test',
    fetch: new FakeFetch().respond(byPath({ 'system/info': json(systemInfo()) })).fetch,
    hubConnectionFactory: (factoryOptions) => {
      const hub = new FakeHub();
      configure(hub);
      hubs.push(hub);
      options.push(factoryOptions);
      return hub;
    },
  });
  return { client, hubs, options };
}

function first<T>(items: readonly T[]): T {
  const item = items[0];
  if (item === undefined) throw new Error('Expected at least one item');
  return item;
}

describe('connection limit', () => {
  it('fails connect() at once with a typed error when negotiation is refused', async () => {
    const { client, hubs } = harness((hub) => {
      hub.startError = NEGOTIATE_REFUSAL;
    });

    const error = await client.connect().catch((e: unknown) => e);

    expect(error).toBeInstanceOf(MoavConnectionLimitError);
    expect(error).toBeInstanceOf(MoavConnectionError);
    expect((error as MoavConnectionLimitError).code).toBe('CONNECTION_LIMIT_EXCEEDED');
    expect(hubs).toHaveLength(1);
    expect(client.connectionState).toBe('disconnected');
    await client.dispose();
  });

  it('does not retry when the gateway closes the transport before the connection is committed', async () => {
    const { client, hubs } = harness((hub) => {
      const start = hub.start.bind(hub);
      hub.start = async () => {
        await start();
        hub.simulateClose(HUB_REFUSAL);
      };
    });

    await expect(client.connect()).rejects.toBeInstanceOf(MoavConnectionLimitError);
    expect(hubs).toHaveLength(1);
    await client.dispose();
  });

  it('rejects reconnect waiters with the typed error while reconnecting continues', async () => {
    const { client, hubs, options } = harness();
    await client.connect();
    first(hubs).simulateReconnecting();
    const waiting = client.connect();

    first(options).onConnectionLimit?.(new MoavConnectionLimitError());

    await expect(waiting).rejects.toBeInstanceOf(MoavConnectionLimitError);
    expect(client.connectionState).toBe('reconnecting');
    const next = client.connect();
    first(hubs).simulateReconnected();
    await next;
    expect(client.connectionState).toBe('connected');
    await client.dispose();
  });

  it('reports a later close for the limit as the typed error and stays disconnected', async () => {
    const { client, hubs } = harness();
    await client.connect();
    first(hubs).simulateReconnecting();
    const waiting = client.connect();

    first(hubs).simulateClose(HUB_REFUSAL);

    await expect(waiting).rejects.toBeInstanceOf(MoavConnectionLimitError);
    await tick(20);
    expect(client.connectionState).toBe('disconnected');
    expect(hubs).toHaveLength(1);
    await client.dispose();
  });

  it('never retries a full gateway immediately', () => {
    const reported: MoavConnectionLimitError[] = [];
    const policy = new JitteredRetryPolicy(
      () => 0.5,
      (error) => reported.push(error),
    );
    const context = { previousRetryCount: 0, elapsedMilliseconds: 0 };

    expect(policy.nextRetryDelayInMilliseconds({ ...context, retryReason: NEGOTIATE_REFUSAL })).toBe(
      MIN_CONNECTION_LIMIT_DELAY_MS,
    );
    expect(policy.nextRetryDelayInMilliseconds({ ...context, retryReason: new Error('socket lost') })).toBe(0);
    expect(reported).toHaveLength(1);
    expect(first(reported).cause).toBe(NEGOTIATE_REFUSAL);
  });

  it('surfaces the real gateway refusal through the real transport', { timeout: 180_000 }, async () => {
    const gateway = await startGateway(90_000, false, { Ingestion__MaxConnections: '1' });
    const holder = new CommunicationClient({ baseUrl: gateway.baseUrl });
    const excess = new CommunicationClient({ baseUrl: gateway.baseUrl });
    try {
      await holder.connect();

      await expect(excess.connect()).rejects.toBeInstanceOf(MoavConnectionLimitError);

      await holder.disconnect();
      // The gateway releases the slot when it has processed the disconnect.
      for (let attempt = 0; excess.connectionState !== 'connected'; attempt++) {
        await excess.connect().catch(async (error: unknown) => {
          if (!(error instanceof MoavConnectionLimitError) || attempt > 50) throw error;
          await tick(100);
        });
      }
    } finally {
      await holder.dispose();
      await excess.dispose();
      await gateway.stop();
    }
  });
});
