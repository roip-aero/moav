// SDK-02 ceilings with controlled transports and timers: attempts, Retry-After, deadlines, one retry owner,
// independent waiters and clean disposal.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { CommunicationClient, MoavApiError, MoavDisposedError, RECONNECT_DELAYS_MS, retryDelay } from '../src/index.js';
import { ack, byPath, FakeFetch, hang, hubFactory, json, KEY, problem, systemInfo } from './helpers/fakes.js';

afterEach(() => {
  vi.useRealTimers();
});

const make = (fake: FakeFetch, options: object = {}) =>
  new CommunicationClient({ baseUrl: 'http://test', fetch: fake.fetch, ...options });

describe('REST resource ceilings', () => {
  it('makes three attempts in total, whatever is configured, waiting for Retry-After', async () => {
    vi.useFakeTimers();
    const fake = new FakeFetch().respond(problem(503, {}, { 'Retry-After': '2' }));
    const client = make(fake, { retry: { maxAttempts: 10 } });
    const call = client.getSystemInfo().catch((e: unknown) => e);
    await vi.advanceTimersByTimeAsync(1999);
    expect(fake.requests).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(2001);
    expect(await call).toBeInstanceOf(MoavApiError);
    expect(fake.requests).toHaveLength(3);
    expect(vi.getTimerCount()).toBe(0);
    await client.dispose();
  });

  it('stops at the caller deadline without further attempts or timers', async () => {
    vi.useFakeTimers();
    const fake = new FakeFetch().respond(problem(503, {}, { 'Retry-After': '5' }));
    const client = make(fake);
    const deadline = new AbortController();
    const call = client.getSystemInfo({ signal: deadline.signal }).catch((e: unknown) => e);
    await vi.advanceTimersByTimeAsync(1000);
    deadline.abort('deadline');
    expect(await call).toBe('deadline');
    await vi.advanceTimersByTimeAsync(60_000);
    expect(fake.requests).toHaveLength(1);
    expect(vi.getTimerCount()).toBe(0);
    await client.dispose();
  });

  it('shares one schema load between waiters, each cancelling independently', async () => {
    let answer: (response: Response) => void = () => undefined;
    const fake = new FakeFetch().respond(() => new Promise<Response>((resolve) => (answer = resolve)));
    const client = make(fake);
    const abort = new AbortController();
    const first = client.getSchema('s', 1, { signal: abort.signal }).catch((e: unknown) => e);
    const second = client.getSchema('s', 1);
    abort.abort('gone');
    expect(await first).toBe('gone');
    answer(Response.json({ schemaId: 's', version: 1, schema: true }));
    expect((await second).schema).toBe(true);
    expect(fake.requests).toHaveLength(1);
    await client.dispose();
    await expect(client.getSchema('s', 1)).rejects.toBeInstanceOf(MoavDisposedError);
  });
});

describe('connection ownership and disposal', () => {
  it('retries the initial connection immediately, then after 1, 2, 5, 10 and 30 s with bounded jitter', async () => {
    expect(RECONNECT_DELAYS_MS).toEqual([0, 1000, 2000, 5000, 10000, 30000]);
    for (const [i, nominal] of RECONNECT_DELAYS_MS.entries()) {
      expect(retryDelay(i, () => 0)).toBe(nominal * 0.8);
      expect(retryDelay(i, () => 1)).toBe(Math.min(30_000, nominal * 1.2));
    }
    vi.useFakeTimers();
    vi.spyOn(Math, 'random').mockReturnValue(0.5); // No jitter: each delay is its nominal value.
    const fake = new FakeFetch().respond(problem(503, {}));
    const client = make(fake);
    const call = client.connect().catch((e: unknown) => e);
    await vi.advanceTimersByTimeAsync(1);
    let attempts = 2; // The first try and the immediate retry.
    expect(fake.requests).toHaveLength(attempts);
    for (const nominal of [...RECONNECT_DELAYS_MS.slice(1), 30_000]) {
      await vi.advanceTimersByTimeAsync(nominal - 2);
      expect(fake.requests).toHaveLength(attempts);
      await vi.advanceTimersByTimeAsync(2);
      expect(fake.requests).toHaveLength(++attempts);
    }
    vi.mocked(Math.random).mockRestore();
    await client.dispose();
    await client.dispose();
    expect(await call).toBeInstanceOf(MoavDisposedError);
    expect(vi.getTimerCount()).toBe(0);
  });

  it('keeps other connect() waiters when one aborts, and leaves nothing behind after repeated disposal', async () => {
    vi.useFakeTimers();
    let release: () => void = () => undefined;
    const fake = new FakeFetch().respond(byPath({ 'system/info': json(systemInfo()), catalog: hang() }));
    const { factory, hubs } = hubFactory((hub) => {
      hub.startGate = new Promise<void>((resolve) => (release = resolve));
    });
    const client = make(fake, { hubConnectionFactory: factory, cache: { capacity: 1 } });
    const abort = new AbortController();
    const cancelled = client.connect({ signal: abort.signal }).catch((e: unknown) => e);
    const kept = client.connect();
    abort.abort('mine');
    expect(await cancelled).toBe('mine');
    await vi.advanceTimersByTimeAsync(0);
    release();
    await kept;
    expect(hubs).toHaveLength(1);

    const hub = hubs[0];
    if (!hub) throw new Error('no hub');
    hub.onInvoke = (_, method, args) =>
      method === 'Unsubscribe'
        ? Promise.resolve(true)
        : Promise.resolve(ack((args[0] as { subscriptionId: string }).subscriptionId));
    const subscribing = client.subscribeSignals({ streams: [KEY] }).catch((e: unknown) => e);
    await vi.advanceTimersByTimeAsync(0);
    await Promise.all([client.dispose(), client.dispose()]);
    await subscribing;
    hub.simulateReconnecting();
    hub.simulateReconnected();
    await vi.advanceTimersByTimeAsync(120_000);

    expect(vi.getTimerCount()).toBe(0);
    expect(hub.stopCount).toBe(1);
    expect(hubs).toHaveLength(1);
    expect(client.activeSubscriptionCount).toBe(0);
    expect(client.connectionState).toBe('disposed');
  });
});
