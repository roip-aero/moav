// Regression tests for the T-09 round-3 review blockers: reconnect verification, late acceptance after cancellation,
// pre-acknowledgement event buffering, transport shutdown tracking, and fault-triggered release failures.
import { afterEach, describe, expect, it } from 'vitest';
import {
  CommunicationClient,
  MoavCompatibilityError,
  MoavConnectionError,
  MoavDeliveryGapError,
  MoavProtocolError,
} from '../src/index.js';
import type { CommunicationClientOptions, DeliveryGap, SubscriptionAck } from '../src/index.js';
import {
  ack,
  batch,
  FakeFetch,
  hubFactory,
  json,
  KEY,
  problem,
  snapshotChunk,
  snapshotComplete,
  systemInfo,
  tick,
} from './helpers/fakes.js';
import type { FakeHub, RecordedRequest } from './helpers/fakes.js';

const clients: CommunicationClient[] = [];

afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose().catch(() => undefined)));
});

type Responder = (request: RecordedRequest) => Response | Promise<Response>;

function create(responders: Responder[], configure?: (hub: FakeHub) => void) {
  const fake = new FakeFetch().respond(...responders);
  const { factory, hubs } = hubFactory(configure);
  const options: CommunicationClientOptions = {
    baseUrl: 'http://gateway.test',
    fetch: fake.fetch,
    hubConnectionFactory: factory,
  };
  const client = new CommunicationClient(options);
  clients.push(client);
  return { client, hubs, fake };
}

const info = (gatewaySessionId: string, apiVersion = '1.0') => json({ ...systemInfo(apiVersion), gatewaySessionId });

function gate() {
  let open: () => void = () => undefined;
  const promise = new Promise<void>((resolve) => {
    open = resolve;
  });
  return { promise, open };
}

/** A responder that answers only once the gate opens. */
const gated = (g: { promise: Promise<void> }, responder: Responder): Responder => {
  return async (request) => {
    await g.promise;
    return responder(request);
  };
};

const requestedId = (args: unknown[]): string => (args[0] as { subscriptionId: string }).subscriptionId;

const unsubscribes = (hub: FakeHub): unknown[] =>
  hub.invocations.filter((i) => i.method === 'Unsubscribe').map((i) => i.args[0]);

/** Hub that accepts every subscription with an acknowledgement of the given (mutable) session. */
function acceptingWith(session: { id: string }) {
  return (hub: FakeHub): void => {
    hub.onInvoke = (_h, method, args) =>
      method === 'Unsubscribe'
        ? Promise.resolve(true)
        : Promise.resolve({ ...ack(requestedId(args)), gatewaySessionId: session.id });
  };
}

function settledFlag(promise: Promise<unknown>) {
  const state = { settled: false, error: undefined as unknown };
  promise.then(
    () => {
      state.settled = true;
    },
    (error: unknown) => {
      state.settled = true;
      state.error = error;
    },
  );
  return state;
}

describe('reconnect verification (round 3, blocker 1)', () => {
  it('stays reconnecting until the delayed session refresh, shares the wait, and never acks against the old session', async () => {
    const refresh = gate();
    const session = { id: 'session-2' };
    const { client, hubs } = create(
      [info('session-1'), info('session-1'), gated(refresh, info('session-2'))],
      acceptingWith(session),
    );
    await client.connect();
    const hub = hubs[0] as FakeHub;

    hub.simulateReconnecting();
    expect(client.connectionState).toBe('reconnecting');
    hub.simulateReconnected();
    await tick();
    expect(client.connectionState).toBe('reconnecting');
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toBeInstanceOf(MoavConnectionError);

    const first = client.connect();
    const second = client.connect();
    const flags = [settledFlag(first), settledFlag(second)];
    await tick(10);
    expect(flags.map((f) => f.settled)).toEqual([false, false]);

    refresh.open();
    await Promise.all([first, second]);
    expect(client.connectionState).toBe('connected');

    // Acknowledged against the refreshed session.
    await expect(client.subscribeSignals({ streams: [KEY] })).resolves.toMatchObject({ state: 'initializing' });
    // An acknowledgement carrying the previous session is a protocol error.
    session.id = 'session-1';
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toBeInstanceOf(MoavProtocolError);
  });

  it('keeps retrying a failed (transient) refresh while staying reconnecting', async () => {
    const refresh = gate();
    const { client, hubs, fake } = create(
      [info('session-1'), info('session-1'), problem(503, { code: 'UNAVAILABLE' }), gated(refresh, info('session-2'))],
      acceptingWith({ id: 'session-2' }),
    );
    await client.connect();
    const hub = hubs[0] as FakeHub;
    hub.simulateReconnecting();
    hub.simulateReconnected();
    const waiting = settledFlag(client.connect());
    await tick(20);
    // The 503 was retried (immediately, per the schedule) and the retry is still pending.
    expect(fake.requests).toHaveLength(4);
    expect(client.connectionState).toBe('reconnecting');
    expect(waiting.settled).toBe(false);
    refresh.open();
    await tick(10);
    expect(waiting).toMatchObject({ settled: true, error: undefined });
    expect(client.connectionState).toBe('connected');
  });

  it('stops for good when the refreshed gateway is incompatible', async () => {
    const { client, hubs } = create([info('session-1'), info('session-1'), info('session-2', '2.0')]);
    await client.connect();
    const hub = hubs[0] as FakeHub;
    hub.simulateReconnecting();
    const waiting = client.connect();
    hub.simulateReconnected();
    await expect(waiting).rejects.toBeInstanceOf(MoavCompatibilityError);
    expect(client.connectionState).toBe('disconnected');
    expect(hub.stopCount).toBeGreaterThanOrEqual(1);
  });

  it('ignores a verification response from a superseded reconnect', async () => {
    const stale = gate();
    const session = { id: 'session-3' };
    const { client, hubs } = create(
      [info('session-1'), info('session-1'), gated(stale, info('session-2')), info('session-3')],
      acceptingWith(session),
    );
    await client.connect();
    const hub = hubs[0] as FakeHub;
    hub.simulateReconnecting();
    hub.simulateReconnected(); // verification #1: answer delayed
    await tick();
    hub.simulateReconnecting();
    hub.simulateReconnected(); // verification #2: answers session-3
    await client.connect();
    expect(client.connectionState).toBe('connected');

    stale.open(); // the superseded answer (session-2) arrives late
    await tick(10);
    expect(client.connectionState).toBe('connected');
    await expect(client.subscribeSignals({ streams: [KEY] })).resolves.toBeDefined();
    session.id = 'session-2';
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toBeInstanceOf(MoavProtocolError);
  });

  it('rejects reconnect waiters when the client disconnects during verification', async () => {
    const refresh = gate();
    const { client, hubs } = create([info('session-1'), info('session-1'), gated(refresh, info('session-2'))]);
    await client.connect();
    const hub = hubs[0] as FakeHub;
    hub.simulateReconnecting();
    hub.simulateReconnected();
    const waiting = client.connect();
    await client.disconnect();
    await expect(waiting).rejects.toBeInstanceOf(MoavConnectionError);
    refresh.open();
    await tick(10);
    expect(client.connectionState).toBe('disconnected');
  });

  it('discards a transport that reconnects while its session is being read, and retries', async () => {
    const read = gate();
    const session = { id: 'session-3' };
    const { client, hubs } = create(
      [info('session-1'), gated(read, info('session-1')), info('session-3'), info('session-3')],
      acceptingWith(session),
    );
    const connecting = client.connect();
    await tick();
    const first = hubs[0] as FakeHub;
    first.simulateReconnecting();
    first.simulateReconnected();
    read.open();
    await connecting;
    expect(hubs).toHaveLength(2);
    expect(first.stopCount).toBeGreaterThanOrEqual(1);
    expect(client.connectionState).toBe('connected');
    await expect(client.subscribeSignals({ streams: [KEY] })).resolves.toBeDefined();
  });

  it('re-reads the session after the transport starts (gateway restarted between check and start)', async () => {
    const session = { id: 'session-2' };
    const { client } = create([info('session-1'), info('session-2')], acceptingWith(session));
    await client.connect();
    await expect(client.subscribeSignals({ streams: [KEY] })).resolves.toBeDefined();
  });
});

describe('late acceptance after cancellation (round 3, blocker 2)', () => {
  it('releases immediately on a late accepted SubscriptionAck even if the invocation never resolves', async () => {
    let id = '';
    const { client, hubs } = create([info('session-1')], (hub) => {
      hub.onInvoke = (_h, method, args) => {
        if (method === 'Unsubscribe') {
          return Promise.resolve(true);
        }
        id = requestedId(args);
        return new Promise<never>(() => undefined);
      };
    });
    await client.connect();
    const hub = hubs[0] as FakeHub;
    const controller = new AbortController();
    const subscribing = client.subscribeSignals({ streams: [KEY], signal: controller.signal });
    await tick();
    controller.abort();
    await expect(subscribing).rejects.toMatchObject({ name: 'AbortError' });
    expect(unsubscribes(hub)).toEqual([]);

    hub.emit('SubscriptionAck', ack(id));
    hub.emit('SubscriptionAck', ack(id)); // a duplicate must not release twice
    await tick();
    expect(unsubscribes(hub)).toEqual([id]);
    expect(client.activeSubscriptionCount).toBe(0);
  });
});

describe('pre-acknowledgement events are held until the acknowledgement (round 3, blocker 3)', () => {
  const gap = (subscriptionId: string, revision: number, closed = true): DeliveryGap => ({
    gatewaySessionId: 'session-1',
    generation: '1',
    subscriptionId,
    subscriptionRevision: revision,
    afterBatchSequence: '3',
    lost: '2',
    reason: 'bufferOverflow',
    closed,
  });

  function preAck(emit: (hub: FakeHub, id: string) => void, result: (id: string) => SubscriptionAck = (id) => ack(id)) {
    return (hub: FakeHub): void => {
      hub.onInvoke = (self, method, args) => {
        if (method === 'Unsubscribe') {
          return Promise.resolve(true);
        }
        const id = requestedId(args);
        emit(self, id);
        return Promise.resolve(result(id));
      };
    };
  }

  it('a stale SnapshotComplete cannot resolve the snapshot', async () => {
    const { client } = create(
      [info('session-1')],
      preAck((hub, id) => {
        hub.emit('SnapshotComplete', { ...snapshotComplete(id), generation: '0' });
        hub.emit('Snapshot', { ...snapshotChunk(id, 1), subscriptionRevision: 0 });
        hub.emit('Snapshot', snapshotChunk(id, 42));
        hub.emit('SnapshotComplete', snapshotComplete(id));
      }),
    );
    await client.connect();
    const handle = await client.subscribeSignals({ streams: [KEY] });
    const states = await handle.snapshot;
    expect(states).toHaveLength(1);
    expect(states[0]?.latest?.value).toBe(42);
    expect(handle.staleEnvelopes).toBe(2);
    expect(handle.state).toBe('live');
  });

  it('a stale pre-ack closing DeliveryGap neither ends the handle nor suppresses its release', async () => {
    const { client, hubs } = create(
      [info('session-1')],
      preAck((hub, id) => {
        hub.emit('DeliveryGap', gap(id, 0));
        hub.emit('SignalBatch', batch(id, 1, 1));
      }),
    );
    await client.connect();
    const hub = hubs[0] as FakeHub;
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    expect(handle.state).toBe('live');
    expect(handle.staleEnvelopes).toBe(1);
    expect(handle.deliveryGaps).toEqual([]);
    expect(handle.bufferedBatches).toBe(1);
    await handle.dispose();
    expect(unsubscribes(hub)).toEqual([handle.subscriptionId]);
  });

  it('a matching pre-ack closing DeliveryGap is replayed: the call rejects and nothing is released', async () => {
    const { client, hubs } = create(
      [info('session-1')],
      preAck((hub, id) => hub.emit('DeliveryGap', gap(id, 1))),
    );
    await client.connect();
    const hub = hubs[0] as FakeHub;
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toBeInstanceOf(MoavDeliveryGapError);
    await tick();
    expect(unsubscribes(hub)).toEqual([]);
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('replays held events when the SubscriptionAck event arrives first', async () => {
    const { client } = create(
      [info('session-1')],
      preAck((hub, id) => {
        hub.emit('Snapshot', snapshotChunk(id, 7));
        hub.emit('DeliveryGap', gap(id, 1, false));
        hub.emit('SnapshotComplete', snapshotComplete(id));
        hub.emit('SubscriptionAck', ack(id));
      }),
    );
    await client.connect();
    const handle = await client.subscribeSignals({ streams: [KEY] });
    expect(await handle.snapshot).toHaveLength(1);
    expect(handle.deliveryGaps).toHaveLength(1);
    expect(handle.state).toBe('live');
  });
});

describe('transport shutdown is awaited and reported (round 3, blocker 4)', () => {
  it('concurrent disconnect() and dispose() both wait for a delayed stop, which runs once', async () => {
    const slow = gate();
    const { client, hubs } = create([info('session-1')]);
    await client.connect();
    const hub = hubs[0] as FakeHub;
    hub.stopGate = slow.promise;
    const disconnecting = settledFlag(client.disconnect());
    const disposing = settledFlag(client.dispose());
    await tick(10);
    expect(disconnecting.settled).toBe(false);
    expect(disposing.settled).toBe(false);
    slow.open();
    await tick(10);
    expect(disconnecting).toMatchObject({ settled: true, error: undefined });
    expect(disposing).toMatchObject({ settled: true, error: undefined });
    expect(hub.stopCount).toBe(1);
  });

  it('reports a rejected stop while the transport still reports Connected, and dispose retries it', async () => {
    const { client, hubs } = create([info('session-1')]);
    await client.connect();
    const hub = hubs[0] as FakeHub;
    hub.stopError = new Error('stop failed');
    const [disconnected, disposed] = await Promise.allSettled([client.disconnect(), client.dispose()]);
    expect(disconnected).toMatchObject({ status: 'rejected', reason: expect.any(MoavConnectionError) });
    expect(disposed).toMatchObject({ status: 'rejected', reason: expect.any(MoavConnectionError) });
    expect(hub.stopCount).toBe(1);
    // Repeated dispose returns the same settled outcome.
    const again = await client.dispose().catch((e: unknown) => e);
    expect(again).toBe((disposed as PromiseRejectedResult).reason);
  });

  it('retries an earlier failed stop on dispose and succeeds once the transport stops', async () => {
    const { client, hubs } = create([info('session-1')]);
    await client.connect();
    const hub = hubs[0] as FakeHub;
    hub.stopError = new Error('stop failed');
    await expect(client.disconnect()).rejects.toBeInstanceOf(MoavConnectionError);
    hub.stopError = undefined;
    await expect(client.dispose()).resolves.toBeUndefined();
    expect(hub.stopCount).toBe(2);
    expect(hub.state).toBe('Disconnected');
  });

  it('does not report a rejected stop once the transport is no longer connected', async () => {
    const { client, hubs } = create([info('session-1')]);
    await client.connect();
    const hub = hubs[0] as FakeHub;
    hub.stopError = new Error('already closing');
    hub.state = 'Disconnected';
    await expect(client.dispose()).resolves.toBeUndefined();
  });

  it('dispose() waits for a stop started by an unconfirmed Unsubscribe', async () => {
    const slow = gate();
    const { client, hubs } = create([info('session-1')], (hub) => {
      hub.onInvoke = (_h, method, args) =>
        method === 'Unsubscribe' ? Promise.reject(new Error('nope')) : Promise.resolve(ack(requestedId(args)));
    });
    await client.connect();
    const hub = hubs[0] as FakeHub;
    const handle = await client.subscribeSignals({ streams: [KEY] });
    hub.stopGate = slow.promise;
    const unsubscribing = settledFlag(handle.dispose());
    await tick();
    const disposing = settledFlag(client.dispose());
    await tick(10);
    expect(unsubscribing.settled).toBe(false);
    expect(disposing.settled).toBe(false);
    slow.open();
    await tick(10);
    expect(unsubscribing.error).toBeInstanceOf(MoavConnectionError);
    expect(disposing).toMatchObject({ settled: true, error: undefined });
    expect(hub.stopCount).toBe(1);
  });
});

describe('a failed automatic release is reported (round 3, blocker 5)', () => {
  function failingUnsubscribe(hub: FakeHub): void {
    hub.onInvoke = (_h, method, args) =>
      method === 'Unsubscribe' ? Promise.reject(new Error('nope')) : Promise.resolve(ack(requestedId(args)));
  }

  it('dispose() from onError after an overflow fault rejects, and repeated dispose shares the outcome', async () => {
    const { client, hubs } = create([info('session-1')], failingUnsubscribe);
    await client.connect();
    const hub = hubs[0] as FakeHub;
    const handle = await client.subscribeSignals({
      streams: [KEY],
      includeSnapshot: false,
      bufferCapacity: 1,
      overflowPolicy: 'fault',
    });
    let fromOnError: Promise<void> | undefined;
    handle.onError(() => {
      fromOnError = handle.dispose();
    });
    hub.emit('SignalBatch', batch(handle.subscriptionId, 1, 1));
    hub.emit('SignalBatch', batch(handle.subscriptionId, 2, 2));
    expect(handle.state).toBe('faulted');
    const error = await (fromOnError as Promise<void>).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavConnectionError);
    await expect(handle.dispose()).rejects.toBe(error);
    await expect(handle.unsubscribe()).rejects.toBe(error);
    expect(unsubscribes(hub)).toEqual([handle.subscriptionId]);
  });

  it('unsubscribe() after a protocol-violation fault rejects with the release failure', async () => {
    const { client, hubs } = create([info('session-1')], failingUnsubscribe);
    await client.connect();
    const hub = hubs[0] as FakeHub;
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    hub.emit('SignalBatch', { ...batch(handle.subscriptionId, 1, 1), batchSequence: 1 });
    expect(handle.state).toBe('faulted');
    await expect(handle.unsubscribe()).rejects.toBeInstanceOf(MoavConnectionError);
    expect(unsubscribes(hub)).toEqual([handle.subscriptionId]);
  });
});
