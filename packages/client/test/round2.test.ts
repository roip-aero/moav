// Regression tests for the T-09 round-2 review blockers: abort after resolution, acceptance evidence, unconfirmed
// unsubscribe, unbounded reconnect schedule, and subscription identity enforcement.
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  CommunicationClient,
  JitteredRetryPolicy,
  MAX_RETRY_DELAY_MS,
  MoavCompatibilityError,
  MoavConnectionError,
  MoavDeliveryGapError,
  MoavProtocolError,
} from '../src/index.js';
import type { CommunicationClientOptions, DeliveryGap, SignalBatch, SubscriptionAck } from '../src/index.js';
import { ack, batch, FakeFetch, hubFactory, json, KEY, problem, systemInfo, tick } from './helpers/fakes.js';
import type { FakeHub } from './helpers/fakes.js';

const clients: CommunicationClient[] = [];

function create(
  configure?: (hub: FakeHub, index: number) => void,
  options: Partial<CommunicationClientOptions> = {},
  fake = new FakeFetch().respond(json(systemInfo())),
) {
  let created = 0;
  const { factory, hubs } = hubFactory((hub) => configure?.(hub, created++));
  const client = new CommunicationClient({
    baseUrl: 'http://gateway.test',
    fetch: fake.fetch,
    hubConnectionFactory: factory,
    ...options,
  });
  clients.push(client);
  return { client, hubs, fake };
}

async function connected(configure?: (hub: FakeHub) => void) {
  const { client, hubs } = create(configure);
  await client.connect();
  return { client, hub: hubs[0] as FakeHub };
}

afterEach(async () => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  await Promise.all(clients.splice(0).map((c) => c.dispose().catch(() => undefined)));
});

const unsubscribes = (hub: FakeHub): unknown[] =>
  hub.invocations.filter((i) => i.method === 'Unsubscribe').map((i) => i.args[0]);

const requestedId = (args: unknown[]): string => (args[0] as { subscriptionId: string }).subscriptionId;

const gap = (subscriptionId: string, closed: boolean, revision = 1, generation = '1'): DeliveryGap => ({
  gatewaySessionId: 'session-1',
  generation,
  subscriptionId,
  subscriptionRevision: revision,
  afterBatchSequence: '3',
  lost: '2',
  reason: 'bufferOverflow',
  closed,
});

describe('abort after the invocation resolved (round 2, blocker 1)', () => {
  it.each([0, 1, 2, 3, 4])(
    'ends the subscription and releases once when the abort is queued %i microtask(s) after the result',
    async (depth) => {
      const controller = new AbortController();
      const reason = new Error('cancelled late');
      const { client, hub } = await connected((h) => {
        h.onInvoke = (_h, method, args) => {
          if (method === 'Unsubscribe') {
            return Promise.resolve(true);
          }
          const queue = (n: number): void => {
            queueMicrotask(() => (n === 0 ? controller.abort(reason) : queue(n - 1)));
          };
          queue(depth);
          return Promise.resolve(ack(requestedId(args)));
        };
      });
      const outcome = await client.subscribeSignals({ streams: [KEY], signal: controller.signal }).then(
        (handle) => handle,
        (error: unknown) => error,
      );
      await tick();
      if (depth <= 1) {
        // The abort lands before the subscribe continuation runs: the call must reject with the reason.
        expect(outcome).toBe(reason);
      } else if (outcome !== reason) {
        // Later aborts may land after the handle was returned: the lifetime signal then unsubscribes it.
        expect((outcome as { state: string }).state).toBe('closed');
      }
      const [request] = hub.subscribeRequests();
      expect(unsubscribes(hub)).toEqual([request?.subscriptionId]);
      expect(client.activeSubscriptionCount).toBe(0);
      expect(hub.state).toBe('Connected');
    },
  );
});

describe('an accepted SubscriptionAck event is evidence of acceptance (round 2, blocker 2)', () => {
  it('releases once when the invocation is rejected after an accepted ack event (connection open)', async () => {
    const { client, hub } = await connected((h) => {
      h.onInvoke = (self, method, args) => {
        if (method === 'Unsubscribe') {
          return Promise.resolve(true);
        }
        self.emit('SubscriptionAck', ack(requestedId(args)));
        return Promise.reject(new Error('transient invocation failure'));
      };
    });
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toMatchObject({ code: 'SUBSCRIPTION_FAILED' });
    await tick();
    expect(unsubscribes(hub)).toEqual([hub.subscribeRequests()[0]?.subscriptionId]);
    expect(hub.state).toBe('Connected');
    expect(client.connectionState).toBe('connected');
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('releases once when a malformed confirmation follows an accepted ack event (connection open)', async () => {
    const { client, hub } = await connected((h) => {
      h.onInvoke = (self, method, args) => {
        if (method === 'Unsubscribe') {
          return Promise.resolve(true);
        }
        self.emit('SubscriptionAck', ack(requestedId(args)));
        return Promise.resolve({ subscriptionId: requestedId(args), accepted: 'yes' });
      };
    });
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toBeInstanceOf(MoavProtocolError);
    await tick();
    expect(unsubscribes(hub)).toEqual([hub.subscribeRequests()[0]?.subscriptionId]);
    expect(hub.state).toBe('Connected');
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('treats a rejecting result after an accepted ack event as a protocol error and releases once', async () => {
    const { client, hub } = await connected((h) => {
      h.onInvoke = (self, method, args) => {
        if (method === 'Unsubscribe') {
          return Promise.resolve(true);
        }
        self.emit('SubscriptionAck', ack(requestedId(args)));
        return Promise.resolve(ack(requestedId(args), false));
      };
    });
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toBeInstanceOf(MoavProtocolError);
    await tick();
    expect(unsubscribes(hub)).toHaveLength(1);
  });

  it('releases once when an ack event arrives after cancellation and the invocation then fails', async () => {
    const controller = new AbortController();
    let fail: (error: Error) => void = () => undefined;
    let id = '';
    const { client, hub } = await connected((h) => {
      h.onInvoke = (_h, method, args) => {
        if (method === 'Unsubscribe') {
          return Promise.resolve(true);
        }
        id = requestedId(args);
        return new Promise<SubscriptionAck>((_resolve, reject) => {
          fail = reject;
        });
      };
    });
    const subscribing = client.subscribeSignals({ streams: [KEY], signal: controller.signal });
    await tick();
    controller.abort();
    await expect(subscribing).rejects.toMatchObject({ name: 'AbortError' });
    hub.emit('SubscriptionAck', ack(id));
    fail(new Error('lost'));
    await tick();
    expect(unsubscribes(hub)).toEqual([id]);
    expect(client.activeSubscriptionCount).toBe(0);
  });
});

describe('unconfirmed Unsubscribe stops the connection (round 2, blocker 3)', () => {
  it('rejects dispose() with MoavConnectionError, keeps routing until then, and stops the connection', async () => {
    let failUnsubscribe: (error: Error) => void = () => undefined;
    const { client, hub } = await connected((h) => {
      h.onInvoke = (_h, method, args) =>
        method === 'Unsubscribe'
          ? new Promise((_resolve, reject) => {
              failUnsubscribe = reject;
            })
          : Promise.resolve(ack(requestedId(args)));
    });
    const first = await client.subscribeSignals({ streams: [KEY] });
    const other = await client.subscribeSignals({ streams: [KEY] });

    const disposing = first.dispose();
    const disposeResult = disposing.then(
      () => undefined,
      (error: unknown) => error,
    );
    await tick();
    expect(unsubscribes(hub)).toEqual([first.subscriptionId]);
    expect(first.state).toBe('closed');
    // Routing ownership is kept while the removal is unconfirmed.
    expect(client.activeSubscriptionCount).toBe(2);

    failUnsubscribe(new Error('invocation failed'));
    const error = await disposeResult;
    expect(error).toBeInstanceOf(MoavConnectionError);
    expect((error as MoavConnectionError).message).toContain('connection was stopped');
    expect(hub.stopCount).toBeGreaterThanOrEqual(1);
    expect(hub.state).toBe('Disconnected');
    expect(client.connectionState).toBe('disconnected');
    expect(other.state).toBe('interrupted');
    expect(client.activeSubscriptionCount).toBe(0);
    // Later calls share the settled outcome and send nothing more.
    await expect(first.unsubscribe()).rejects.toBe(error);
    expect(unsubscribes(hub)).toEqual([first.subscriptionId]);
  });

  it('treats an Unsubscribe result of false as confirmed (already gone) and keeps the connection', async () => {
    const { client, hub } = await connected((h) => {
      h.onInvoke = (_h, method, args) =>
        method === 'Unsubscribe' ? Promise.resolve(false) : Promise.resolve(ack(requestedId(args)));
    });
    const handle = await client.subscribeSignals({ streams: [KEY] });
    await expect(handle.dispose()).resolves.toBeUndefined();
    expect(hub.state).toBe('Connected');
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('treats a non-boolean Unsubscribe result as unconfirmed', async () => {
    const { client, hub } = await connected((h) => {
      h.onInvoke = (_h, method, args) =>
        method === 'Unsubscribe' ? Promise.resolve('ok') : Promise.resolve(ack(requestedId(args)));
    });
    const handle = await client.subscribeSignals({ streams: [KEY] });
    await expect(handle.unsubscribe()).rejects.toBeInstanceOf(MoavConnectionError);
    expect(hub.state).toBe('Disconnected');
  });

  it('resolves without invoking when the owning connection is already gone', async () => {
    const { client, hub } = await connected((h) => {
      h.onInvoke = (_h, method, args) =>
        method === 'Unsubscribe' ? Promise.reject(new Error('unexpected')) : Promise.resolve(ack(requestedId(args)));
    });
    const handle = await client.subscribeSignals({ streams: [KEY] });
    hub.simulateClose(new Error('socket lost'));
    await expect(handle.dispose()).resolves.toBeUndefined();
    expect(unsubscribes(hub)).toEqual([]);
  });
});

describe('connect retries until stopped (round 2, blocker 4)', () => {
  it('never gives up and never exceeds 30 s, jitter included', () => {
    for (const random of [() => 0, () => 0.5, () => 0.999999, () => 1]) {
      const policy = new JitteredRetryPolicy(random);
      for (let count = 0; count < 200; count++) {
        const delay = policy.nextRetryDelayInMilliseconds({
          previousRetryCount: count,
          elapsedMilliseconds: 0,
          retryReason: new Error('x'),
        });
        expect(delay).not.toBeNull();
        expect(delay).toBeLessThanOrEqual(MAX_RETRY_DELAY_MS);
        expect(delay).toBeGreaterThanOrEqual(0);
      }
    }
    const max = new JitteredRetryPolicy(() => 1);
    const at = (count: number): number =>
      max.nextRetryDelayInMilliseconds({ previousRetryCount: count, elapsedMilliseconds: 0, retryReason: new Error() });
    expect([0, 1, 2, 3, 4].map(at)).toEqual([0, 1200, 2400, 6000, 12000]);
    expect(at(5)).toBe(30_000);
    expect(at(1000)).toBe(30_000);
  });

  async function advanceUntil(done: () => boolean, stepMs = 1000, maxSteps = 1000): Promise<void> {
    for (let i = 0; i < maxSteps && !done(); i++) {
      await vi.advanceTimersByTimeAsync(stepMs);
    }
  }

  it('exhausts the initial schedule, then retries every 30 s until the gateway answers', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    vi.spyOn(Math, 'random').mockReturnValue(0.5);
    const started: number[] = [];
    const failures = 9;
    const { client, hubs } = create((hub, index) => {
      started.push(Date.now());
      if (index < failures) {
        hub.startError = new Error('negotiate failed');
      }
    });
    let settled = false;
    const connecting = client.connect().finally(() => {
      settled = true;
    });
    await advanceUntil(() => settled);
    await expect(connecting).resolves.toBeUndefined();
    expect(hubs).toHaveLength(failures + 1);
    const deltas = started.slice(1).map((t, i) => t - (started[i] ?? 0));
    expect(deltas).toEqual([0, 1000, 2000, 5000, 10000, 30000, 30000, 30000, 30000]);
    expect(client.connectionState).toBe('connected');
  });

  it('also retries transient system-info failures, one REST attempt per try', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    vi.spyOn(Math, 'random').mockReturnValue(0.5);
    const fake = new FakeFetch().respond(
      problem(503, { code: 'UNAVAILABLE' }),
      problem(503, { code: 'UNAVAILABLE' }),
      json(systemInfo()),
    );
    const { client, hubs } = create(undefined, {}, fake);
    let settled = false;
    const connecting = client.connect().finally(() => {
      settled = true;
    });
    await advanceUntil(() => settled);
    await expect(connecting).resolves.toBeUndefined();
    // Two failed pre-checks, then the pre-check and the post-start session read of the successful try.
    expect(fake.requests).toHaveLength(4);
    expect(hubs).toHaveLength(1);
  });

  it('stops retrying when disconnect() cancels the attempt', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    vi.spyOn(Math, 'random').mockReturnValue(0.5);
    const { client, hubs } = create((hub) => {
      hub.startError = new Error('negotiate failed');
    });
    const connecting = client.connect();
    const outcome = connecting.then(
      () => undefined,
      (error: unknown) => error,
    );
    await advanceUntil(() => hubs.length >= 6);
    await client.disconnect();
    expect(await outcome).toBeInstanceOf(MoavConnectionError);
    const count = hubs.length;
    await vi.advanceTimersByTimeAsync(10 * 60_000);
    expect(hubs).toHaveLength(count);
    expect(client.connectionState).toBe('disconnected');
  });

  it('stops retrying when the client is disposed', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    vi.spyOn(Math, 'random').mockReturnValue(0.5);
    const { client, hubs } = create((hub) => {
      hub.startError = new Error('negotiate failed');
    });
    const outcome = client.connect().then(
      () => undefined,
      (error: unknown) => error,
    );
    await advanceUntil(() => hubs.length >= 3);
    await client.dispose();
    expect(await outcome).toMatchObject({ name: 'MoavDisposedError' });
    const count = hubs.length;
    await vi.advanceTimersByTimeAsync(10 * 60_000);
    expect(hubs).toHaveLength(count);
  });

  it('honours an optional connectTimeoutMs deadline', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    vi.spyOn(Math, 'random').mockReturnValue(0.5);
    const { client, hubs } = create(
      (hub) => {
        hub.startError = new Error('negotiate failed');
      },
      { connectTimeoutMs: 4_000 },
    );
    let settled = false;
    const outcome = client
      .connect()
      .then(
        () => undefined,
        (error: unknown) => error,
      )
      .finally(() => {
        settled = true;
      });
    await advanceUntil(() => settled);
    // Tries at 0, 0, 1 and 3 s; the next wait (5 s) would pass the 4 s deadline.
    expect(hubs).toHaveLength(4);
    expect(await outcome).toBeInstanceOf(MoavConnectionError);
  });

  it('does not retry a permanent incompatibility', async () => {
    const fake = new FakeFetch().respond(json(systemInfo('2.0')));
    const { client, hubs } = create(undefined, {}, fake);
    await expect(client.connect()).rejects.toBeInstanceOf(MoavCompatibilityError);
    expect(fake.requests).toHaveLength(1);
    expect(hubs).toHaveLength(0);
  });
});

describe('subscription identity (round 2, blocker 5)', () => {
  function accepting(respond: (id: string) => unknown = (id) => ack(id)) {
    return (h: FakeHub): void => {
      h.onInvoke = (_h, method, args) =>
        method === 'Unsubscribe' ? Promise.resolve(true) : Promise.resolve(respond(requestedId(args)));
    };
  }

  it('rejects a confirmation for another subscriptionId and releases the implied acceptance', async () => {
    const { client, hub } = await connected(accepting(() => ack('someone-else')));
    const error = await client.subscribeSignals({ streams: [KEY], subscriptionId: 'mine' }).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavProtocolError);
    expect((error as MoavProtocolError).path).toBe('$.subscriptionId');
    await tick();
    expect(unsubscribes(hub)).toEqual(['mine']);
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('rejects a confirmation from another gateway session and releases it', async () => {
    const { client, hub } = await connected(accepting((id) => ({ ...ack(id), gatewaySessionId: 'session-0' })));
    await expect(client.subscribeSignals({ streams: [KEY], subscriptionId: 's' })).rejects.toBeInstanceOf(
      MoavProtocolError,
    );
    await tick();
    expect(unsubscribes(hub)).toEqual(['s']);
  });

  it('rejects a confirmation that contradicts the accepted ack event (other revision)', async () => {
    const { client, hub } = await connected((h) => {
      h.onInvoke = (self, method, args) => {
        if (method === 'Unsubscribe') {
          return Promise.resolve(true);
        }
        self.emit('SubscriptionAck', ack(requestedId(args)));
        return Promise.resolve({ ...ack(requestedId(args)), revision: 2 });
      };
    });
    await expect(client.subscribeSignals({ streams: [KEY] })).rejects.toBeInstanceOf(MoavProtocolError);
    await tick();
    expect(unsubscribes(hub)).toHaveLength(1);
  });

  it('drops and counts stale batches (other revision, generation or session) without ending the handle', async () => {
    const { client, hub } = await connected(accepting());
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const received: SignalBatch[] = [];
    handle.onBatch((b) => received.push(b));
    const id = handle.subscriptionId;
    hub.emit('SignalBatch', { ...batch(id, 1, 1), subscriptionRevision: 0 });
    hub.emit('SignalBatch', { ...batch(id, 2, 2), generation: '0' });
    hub.emit('SignalBatch', { ...batch(id, 3, 3), gatewaySessionId: 'session-0' });
    hub.emit('SignalBatch', batch(id, 4, 4));
    await tick();
    expect(handle.staleEnvelopes).toBe(3);
    expect(received.map((b) => b.batchSequence)).toEqual(['4']);
    expect(handle.state).toBe('live');
    expect(handle.discontinuities).toBe(0);
  });

  it('does not let a stale closing DeliveryGap end a newer subscription', async () => {
    const { client, hub } = await connected(accepting());
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    const errors: Error[] = [];
    handle.onError((e) => errors.push(e));
    hub.emit('DeliveryGap', gap(handle.subscriptionId, true, 0));
    hub.emit('DeliveryGap', gap(handle.subscriptionId, true, 1, '0'));
    hub.emit('DeliveryGap', { ...gap(handle.subscriptionId, true), gatewaySessionId: 'session-0' });
    await tick();
    expect(handle.state).toBe('live');
    expect(handle.staleEnvelopes).toBe(3);
    expect(handle.deliveryGaps).toEqual([]);
    expect(errors).toEqual([]);

    // The matching gap still closes it.
    hub.emit('DeliveryGap', gap(handle.subscriptionId, true));
    await tick();
    expect(handle.state).toBe('faulted');
    expect(errors[0]).toBeInstanceOf(MoavDeliveryGapError);
  });

  it('drops pre-acknowledgement envelopes that do not match the acknowledgement', async () => {
    const { client } = await connected((h) => {
      h.onInvoke = (self, method, args) => {
        if (method === 'Unsubscribe') {
          return Promise.resolve(true);
        }
        const id = requestedId(args);
        self.emit('SubscriptionAck', { ...ack(id), gatewaySessionId: 'session-0' });
        self.emit('SignalBatch', { ...batch(id, 1, 1), generation: '7' });
        self.emit('SignalBatch', { ...batch(id, 2, 2), gatewaySessionId: 'session-0' });
        self.emit('SignalBatch', batch(id, 3, 3));
        return Promise.resolve(ack(id));
      };
    });
    const handle = await client.subscribeSignals({ streams: [KEY], includeSnapshot: false });
    expect(handle.staleEnvelopes).toBe(3);
    expect(handle.bufferedBatches).toBe(1);
    const received: string[] = [];
    handle.onBatch((b) => received.push(b.batchSequence));
    await tick();
    expect(received).toEqual(['3']);
  });
});
