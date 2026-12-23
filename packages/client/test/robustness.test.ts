// Regression tests for the T-09 review blockers: cancellation, release-once, connect/teardown races, callback order.
import { afterEach, describe, expect, it } from 'vitest';
import { CommunicationClient, MoavConnectionError, MoavDisposedError } from '../src/index.js';
import type { CommunicationClientOptions, SubscriptionAck } from '../src/index.js';
import { ack, batch, FakeFetch, hubFactory, json, KEY, systemInfo, tick } from './helpers/fakes.js';
import type { FakeHub } from './helpers/fakes.js';

const clients: CommunicationClient[] = [];

function create(configure?: (hub: FakeHub) => void, options: Partial<CommunicationClientOptions> = {}) {
  const fake = new FakeFetch().respond(json(systemInfo()));
  const { factory, hubs } = hubFactory(configure);
  const client = new CommunicationClient({
    baseUrl: 'http://gateway.test',
    fetch: fake.fetch,
    hubConnectionFactory: factory,
    ...options,
  });
  clients.push(client);
  return { client, hubs };
}

async function connected(options: Partial<CommunicationClientOptions> = {}) {
  const { client, hubs } = create(undefined, options);
  await client.connect();
  return { client, hub: hubs[0] as FakeHub };
}

afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose()));
});

const unsubscribes = (hub: FakeHub): unknown[] =>
  hub.invocations.filter((i) => i.method === 'Unsubscribe').map((i) => i.args[0]);

/** SubscribeSignals answers only when the test resolves it. */
function deferSubscribe(hub: FakeHub) {
  const state: { id: string; resolve: (ack: SubscriptionAck) => void } = { id: '', resolve: () => undefined };
  hub.onInvoke = (_hub, method, args) => {
    if (method === 'Unsubscribe') {
      return Promise.resolve(true);
    }
    state.id = (args[0] as { subscriptionId: string }).subscriptionId;
    return new Promise<SubscriptionAck>((resolve) => {
      state.resolve = resolve;
    });
  };
  return state;
}

describe('cancellation is decided by the signal (blocker 1)', () => {
  it('rejects with a custom abort reason and releases a late acceptance once', async () => {
    const { client, hub } = await connected();
    const pending = deferSubscribe(hub);
    const controller = new AbortController();
    const reason = new Error('cancelled by the app');
    const subscribing = client.subscribeSignals({ streams: [KEY], signal: controller.signal });
    await tick();
    controller.abort(reason);
    await expect(subscribing).rejects.toBe(reason);
    // Only the wire route survives cancellation. No pending handle remains.
    expect(client.activeSubscriptionCount).toBe(0);
    pending.resolve(ack(pending.id));
    await tick();
    expect(unsubscribes(hub)).toEqual([pending.id]);
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('handles AbortSignal.timeout() and releases a late acceptance once', async () => {
    const { client, hub } = await connected();
    const pending = deferSubscribe(hub);
    const subscribing = client.subscribeSignals({ streams: [KEY], signal: AbortSignal.timeout(20) });
    const error = await subscribing.catch((e: unknown) => e);
    expect((error as Error).name).toBe('TimeoutError');
    pending.resolve(ack(pending.id));
    await tick();
    expect(unsubscribes(hub)).toEqual([pending.id]);
  });

  it('releases once when the abort follows a SubscriptionAck event but precedes the invocation result', async () => {
    const { client, hub } = await connected();
    const pending = deferSubscribe(hub);
    const controller = new AbortController();
    const subscribing = client.subscribeSignals({ streams: [KEY], signal: controller.signal });
    await tick();
    hub.emit('SubscriptionAck', ack(pending.id));
    controller.abort(new Error('stop'));
    await expect(subscribing).rejects.toThrow('stop');
    pending.resolve(ack(pending.id));
    await tick();
    expect(unsubscribes(hub)).toEqual([pending.id]);
  });

  it('does not release a late rejection', async () => {
    const { client, hub } = await connected();
    const pending = deferSubscribe(hub);
    const controller = new AbortController();
    const subscribing = client.subscribeSignals({ streams: [KEY], signal: controller.signal });
    await tick();
    controller.abort();
    await expect(subscribing).rejects.toMatchObject({ name: 'AbortError' });
    pending.resolve(ack(pending.id, false));
    await tick();
    expect(unsubscribes(hub)).toEqual([]);
  });
});

describe('every accepted, locally faulted subscription is released exactly once (blocker 2)', () => {
  it('releases an acceptance that arrives after a pre-acknowledgement overflow', async () => {
    const { client, hub } = await connected();
    let id = '';
    hub.onInvoke = (_hub, method, args) => {
      if (method === 'Unsubscribe') {
        return Promise.resolve(true);
      }
      id = (args[0] as { subscriptionId: string }).subscriptionId;
      hub.emit('SignalBatch', batch(id, 1, 1));
      hub.emit('SignalBatch', batch(id, 2, 2));
      return Promise.resolve(ack(id));
    };
    await expect(
      client.subscribeSignals({ streams: [KEY], includeSnapshot: false, bufferCapacity: 1, overflowPolicy: 'fault' }),
    ).rejects.toMatchObject({ code: 'BUFFER_OVERFLOW' });
    await tick();
    expect(unsubscribes(hub)).toEqual([id]);
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('releases once when the overflow follows the SubscriptionAck event but precedes the result', async () => {
    const { client, hub } = await connected();
    let id = '';
    hub.onInvoke = (_hub, method, args) => {
      if (method === 'Unsubscribe') {
        return Promise.resolve(true);
      }
      id = (args[0] as { subscriptionId: string }).subscriptionId;
      hub.emit('SubscriptionAck', ack(id));
      hub.emit('SignalBatch', batch(id, 1, 1));
      hub.emit('SignalBatch', batch(id, 2, 2));
      return Promise.resolve(ack(id));
    };
    await expect(
      client.subscribeSignals({ streams: [KEY], includeSnapshot: false, bufferCapacity: 1, overflowPolicy: 'fault' }),
    ).rejects.toMatchObject({ code: 'BUFFER_OVERFLOW' });
    await tick();
    expect(unsubscribes(hub)).toEqual([id]);
  });

  it('releases once when onError disposes the handle synchronously after an acknowledged overflow', async () => {
    const { client, hub } = await connected();
    hub.onInvoke = (_hub, method, args) =>
      method === 'Unsubscribe'
        ? Promise.resolve(true)
        : Promise.resolve(ack((args[0] as { subscriptionId: string }).subscriptionId));
    const handle = await client.subscribeSignals({
      streams: [KEY],
      includeSnapshot: false,
      bufferCapacity: 1,
      overflowPolicy: 'fault',
    });
    let disposal: Promise<void> | undefined;
    handle.onError(() => {
      disposal = handle.dispose();
    });
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2));
    expect(handle.state).toBe('faulted');
    expect(disposal).toBeDefined();
    await disposal;
    await handle.unsubscribe();
    await tick();
    expect(unsubscribes(hub)).toEqual([handle.subscriptionId]);
  });
});

describe('teardown during connection startup (blocker 3)', () => {
  function gated() {
    let open!: () => void;
    const gate = new Promise<void>((resolve) => {
      open = resolve;
    });
    return { gate, open };
  }

  it('disconnect stops the starting transport, settles the attempt, and a later connect starts fresh', async () => {
    const { gate } = gated();
    const { client, hubs } = create((hub) => {
      if (hubs.length === 0) {
        hub.startGate = gate;
      }
    });
    const connecting = client.connect();
    await tick();
    expect(client.connectionState).toBe('connecting');
    expect(hubs).toHaveLength(1);
    await client.disconnect();
    await expect(connecting).rejects.toBeInstanceOf(MoavConnectionError);
    expect(hubs[0]?.stopCount).toBeGreaterThanOrEqual(1);
    expect(hubs[0]?.state).toBe('Disconnected');
    expect(client.connectionState).toBe('disconnected');

    await client.connect();
    expect(hubs).toHaveLength(2);
    expect(client.connectionState).toBe('connected');
    expect(hubs[1]?.state).toBe('Connected');
  });

  it('dispose during startup stops the transport and rejects the attempt with MoavDisposedError', async () => {
    const { gate, open } = gated();
    const { client, hubs } = create((hub) => {
      hub.startGate = gate;
    });
    const connecting = client.connect();
    await tick();
    await client.dispose();
    await expect(connecting).rejects.toBeInstanceOf(MoavDisposedError);
    open();
    await tick();
    expect(hubs[0]?.state).toBe('Disconnected');
    expect(client.connectionState).toBe('disposed');
  });

  it('a connect() right after disconnect() does not share the invalidated attempt', async () => {
    const { gate } = gated();
    const { client, hubs } = create((hub) => {
      if (hubs.length === 0) {
        hub.startGate = gate;
      }
    });
    const first = client.connect();
    await tick();
    const teardown = client.disconnect();
    const second = client.connect();
    await teardown;
    await expect(first).rejects.toBeInstanceOf(MoavConnectionError);
    await expect(second).resolves.toBeUndefined();
    expect(client.connectionState).toBe('connected');
  });

  it('retries a failed transport start on the schedule within connectTimeoutMs', async () => {
    const { client, hubs } = create(
      (hub) => {
        if (hubs.length === 0) {
          hub.startError = new Error('negotiate failed');
        }
      },
      { connectTimeoutMs: 5_000 },
    );
    await client.connect();
    expect(hubs).toHaveLength(2);
    expect(hubs[0]?.stopCount).toBeGreaterThanOrEqual(1);
    expect(client.connectionState).toBe('connected');
  });

  it('gives up immediately with connectTimeoutMs: 0', async () => {
    const { client, hubs } = create(
      (hub) => {
        hub.startError = new Error('negotiate failed');
      },
      { connectTimeoutMs: 0 },
    );
    await expect(client.connect()).rejects.toThrow('negotiate failed');
    expect(hubs).toHaveLength(1);
    expect(client.connectionState).toBe('disconnected');
  });
});

describe('serialized callback delivery (blocker 4)', () => {
  it('never lets a live batch overtake the backlog handed to the first callback', async () => {
    const { client, hub } = await connected();
    hub.onInvoke = (_hub, method, args) => {
      if (method === 'Unsubscribe') {
        return Promise.resolve(true);
      }
      const id = (args[0] as { subscriptionId: string }).subscriptionId;
      hub.emit('SignalBatch', batch(id, 1, 1));
      hub.emit('SignalBatch', batch(id, 2, 2));
      return Promise.resolve(ack(id));
    };
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const seen: string[] = [];
    handle.onBatch((b) => seen.push(b.batchSequence));
    // Arrives synchronously, before the backlog microtask runs.
    hub.emit('SignalBatch', batch(handle.subscriptionId, 3, 3));
    await tick();
    hub.emit('SignalBatch', batch(handle.subscriptionId, 4, 4));
    expect(seen).toEqual(['1', '2', '3', '4']);
  });

  it('keeps order when a callback triggers re-entrant delivery', async () => {
    const { client, hub } = await connected();
    hub.onInvoke = (_hub, method, args) =>
      method === 'Unsubscribe'
        ? Promise.resolve(true)
        : Promise.resolve(ack((args[0] as { subscriptionId: string }).subscriptionId));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const seen: string[] = [];
    handle.onBatch((b) => {
      seen.push(b.batchSequence);
      if (b.batchSequence === '1') {
        hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2));
      }
    });
    handle.onBatch((b) => seen.push(`second:${b.batchSequence}`));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    expect(seen).toEqual(['1', 'second:1', '2', 'second:2']);
  });

  it('does not buffer or replay a batch to the next consumer when a callback removes itself', async () => {
    const { client, hub } = await connected();
    hub.onInvoke = (_hub, method, args) =>
      method === 'Unsubscribe'
        ? Promise.resolve(true)
        : Promise.resolve(ack((args[0] as { subscriptionId: string }).subscriptionId));
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const first: string[] = [];
    const off = handle.onBatch((b) => {
      first.push(b.batchSequence);
      off();
    });
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    expect(first).toEqual(['1']);
    expect(handle.bufferedBatches).toBe(0);
    const next: string[] = [];
    handle.onBatch((b) => next.push(b.batchSequence));
    await tick();
    hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2));
    expect(next).toEqual(['2']);
  });
});
