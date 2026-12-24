import { readFileSync } from 'node:fs';
import { it, expect, vi } from 'vitest';
import { CommunicationClient, LosslessNumber, MoavApiError, MoavProtocolError } from '../src/index.js';
import { FakeFetch, json, hubFactory, systemInfo } from './helpers/fakes.js';

const wire = JSON.parse(
  readFileSync(new URL('../../../contracts/fixtures/requests/wire.json', import.meta.url), 'utf8'),
) as {
  submit: { providerId: string; operationId: string; operationVersion: number; input: unknown; idempotencyKey: string };
  details: Record<string, { requestId: string; status: string; outcome?: object }>;
  problem: object;
  requestChanged: object;
  accepted: { body: { requestId: string } };
};
const baseUrl = 'http://localhost';
it('waits for REST detail and distinguishes every terminal outcome including declared null', async () => {
  for (const detail of Object.values(wire.details)) {
    if (!detail.outcome) continue;
    const transport = new FakeFetch().respond(
      json({ ...wire.accepted.body, requestId: detail.requestId }, 202),
      json(detail),
    );
    const client = new CommunicationClient({ baseUrl, fetch: transport.fetch });
    expect(await client.execute(wire.submit)).toEqual(detail);
    await client.dispose();
  }
});
it('rejects missing results and preserves admission problems', async () => {
  const transport = new FakeFetch().respond(
    json(wire.problem, 409),
    json({ ...wire.details['succeeded'], outcome: { completedAt: '2026-01-01T10:00:01Z', effectUncertain: false } }),
  );
  const client = new CommunicationClient({ baseUrl, fetch: transport.fetch });
  await expect(client.submit(wire.submit)).rejects.toMatchObject({ status: 409, problem: wire.problem });
  await expect(client.getRequest('req-0001')).rejects.toThrow(MoavProtocolError);
});
it('replays the exact keyed JSON even if the caller mutates input after a lost response', async () => {
  const bodies: unknown[] = [];
  const input = { n: new LosslessNumber('9007199254740993.001') };
  const client = new CommunicationClient({
    baseUrl,
    retry: { baseDelayMs: 1 },
    fetch: async (_, init) => {
      bodies.push(init.body);
      if (bodies.length === 1) {
        input.n = new LosslessNumber('2');
        throw new Error('lost');
      }
      return Response.json(
        { ...wire.accepted.body, status: 'running', revision: '2', replayed: true },
        { status: 202 },
      );
    },
  });
  const h = await client.submit({ ...wire.submit, input });
  expect(h.accepted.replayed).toBe(true);
  expect(bodies).toEqual([bodies[0], bodies[0]]);
  expect(bodies[0]).toContain('"n":9007199254740993.001');
  h.dispose();
});
it('aborting one wait or releasing the handle never posts cancellation', async () => {
  const transport = new FakeFetch().respond(json(wire.accepted.body, 202), json(wire.details['accepted']));
  const client = new CommunicationClient({ baseUrl, fetch: transport.fetch });
  const h = await client.submit(wire.submit);
  const ac = new AbortController();
  const first = h.wait({ signal: ac.signal });
  ac.abort();
  await expect(first).rejects.toMatchObject({ name: 'AbortError' });
  const second = h.wait();
  h.dispose();
  await expect(second).rejects.toThrow();
  expect(transport.requests.filter((r) => r.method === 'POST')).toHaveLength(1);
});

it('reconciles early, skipped and stale notifications and recovers a missed result after reconnect', async () => {
  let current: unknown = wire.details['accepted'];
  let id = '';
  const { factory, hubs } = hubFactory((h) => {
    h.onInvoke = async (hub, method, args) => {
      if (method === 'Unsubscribe') return true;
      id = (args[0] as { subscriptionId: string }).subscriptionId;
      hub.emit('RequestChanged', {
        ...changed,
        subscriptionId: id,
        revision: '1',
        status: 'accepted',
        hasResult: false,
      });
      return { subscriptionId: id, gatewaySessionId: 'session-1', generation: '1', accepted: true };
    };
  });
  const changed = {
    gatewaySessionId: 'session-1',
    generation: '1',
    requestId: 'req-0001',
    operationId: 'a.generate-sample',
    timestamp: '2026-01-01T10:00:01Z',
    status: 'running',
    hasResult: false,
    batchSequence: '1',
  };
  const client = new CommunicationClient({
    baseUrl,
    hubConnectionFactory: factory,
    fetch: async (url) => Response.json(url.endsWith('system/info') ? systemInfo() : current),
  });
  await client.connect();
  const seen: string[] = [];
  const watch = await client.watchRequests({ requestIds: ['req-0001'] }, (d) => {
    seen.push(d.revision);
  });
  current = { ...wire.details['accepted'], status: 'running', revision: '4' };
  for (const revision of ['4', '4', '2']) hubs[0]?.emit('RequestChanged', { ...changed, subscriptionId: id, revision });
  await vi.waitFor(() => expect(seen).toEqual(['1', '4']));
  hubs[0]?.simulateReconnecting();
  current = { ...wire.details['succeeded'], revision: '5' };
  hubs[0]?.simulateReconnected();
  await vi.waitFor(() => expect(seen).toEqual(['1', '4', '5']));
  await watch.dispose();
  await client.dispose();
});

it('retrieves terminal detail when RequestChanged precedes the submission receipt', async () => {
  let id = '';
  const { factory, hubs } = hubFactory((h) => {
    h.onInvoke = async (_, method, args) => {
      if (method === 'Unsubscribe') return true;
      id = (args[0] as { subscriptionId: string }).subscriptionId;
      return { subscriptionId: id, gatewaySessionId: 'session-1', generation: '1', accepted: true };
    };
  });
  const seen: unknown[] = [];
  const client = new CommunicationClient({
    baseUrl,
    hubConnectionFactory: factory,
    fetch: async (url, init) => {
      if (url.endsWith('system/info')) return Response.json(systemInfo());
      if (init.method === 'POST') {
        hubs[0]?.emit('RequestChanged', { ...wire.requestChanged, subscriptionId: id });
        await vi.waitFor(() => expect(seen).toEqual([wire.details['succeeded']]));
        return Response.json(wire.accepted.body, { status: 202 });
      }
      if (url.endsWith('/requests')) return Response.json({ items: [], hasMore: false });
      return Response.json(wire.details['succeeded']);
    },
  });
  await client.connect();
  const w = await client.watchRequests({ all: true }, (d) => {
    seen.push(d);
  });
  expect(await client.execute(wire.submit)).toEqual(wire.details['succeeded']);
  await w.dispose();
  hubs[0]?.emit('RequestChanged', { ...wire.requestChanged, subscriptionId: id, revision: '6' });
  expect(seen).toHaveLength(1);
  await client.dispose();
});

it('releases a late acceptance after an aborted watch', async () => {
  let accept = () => {};
  let registered = false;
  const { factory } = hubFactory((h) => {
    h.onInvoke = async (_, method, args) => {
      if (method === 'Unsubscribe') {
        const owned = registered;
        registered = false;
        return owned;
      }
      return new Promise((resolve) => {
        accept = () => {
          registered = true;
          resolve({ ...(args[0] as object), gatewaySessionId: 'session-1', generation: '1', accepted: true });
        };
      });
    };
  });
  const client = new CommunicationClient({
    baseUrl,
    hubConnectionFactory: factory,
    fetch: new FakeFetch().respond(json(systemInfo())).fetch,
  });
  await client.connect();
  const ac = new AbortController();
  const pending = client.watchRequests({ all: true }, () => {}, { signal: ac.signal });
  ac.abort();
  await expect(pending).rejects.toMatchObject({ name: 'AbortError' });
  accept();
  await vi.waitFor(() => expect(registered).toBe(false));
  await client.dispose();
});

it('tracks failed releases past the foreground timeout and retries until confirmed', async () => {
  let attempts = 0;
  const { factory } = hubFactory((h) => {
    h.onInvoke = async (_, method, args) => {
      if (method !== 'Unsubscribe')
        return { ...(args[0] as object), gatewaySessionId: 'session-1', generation: '1', accepted: true };
      if (++attempts === 1) throw new Error('temporary');
      return true;
    };
  });
  const client = new CommunicationClient({
    baseUrl,
    requestTimeoutMs: 50,
    hubConnectionFactory: factory,
    fetch: async (url) => Response.json(url.endsWith('system/info') ? systemInfo() : { items: [], hasMore: false }),
  });
  await client.connect();
  const watch = await client.watchRequests({ all: true }, () => {});
  vi.useFakeTimers();
  try {
    const done = watch.dispose();
    await vi.advanceTimersByTimeAsync(50);
    await expect(done).resolves.toBeUndefined();
    expect(client.activeSubscriptionCount).toBe(1);
    await vi.advanceTimersByTimeAsync(1000);
    expect(attempts).toBe(2);
    expect(client.activeSubscriptionCount).toBe(0);
  } finally {
    vi.useRealTimers();
    await client.dispose();
  }
});

it('rejects malformed terminal outcomes shared with the C# client', async () => {
  const cases = JSON.parse(readFileSync(new URL('./malformed-outcomes.json', import.meta.url), 'utf8')) as object[];
  for (const item of cases) {
    const fetch = new FakeFetch().respond(json({ ...wire.details['accepted'], ...item })).fetch;
    const client = new CommunicationClient({ baseUrl, fetch });
    await expect(client.getRequest('req-0001')).rejects.toThrow(MoavProtocolError);
    await client.dispose();
  }
});

it.each([true, false])('observes callback failures (async=%s)', async (asynchronous) => {
  const { factory } = hubFactory((h) => {
    h.onInvoke = async (_, method, args) =>
      method === 'Unsubscribe' || {
        ...(args[0] as object),
        gatewaySessionId: 'session-1',
        generation: '1',
        accepted: true,
      };
  });
  const client = new CommunicationClient({
    baseUrl,
    hubConnectionFactory: factory,
    fetch: async (url) => Response.json(url.endsWith('system/info') ? systemInfo() : wire.details['accepted']),
  });
  await client.connect();
  const failure = new Error('callback failed');
  const fail = () => {
    throw failure;
  };
  try {
    await expect(
      client.watchRequests(
        { requestIds: ['req-0001'] },
        asynchronous
          ? async () => {
              await Promise.resolve();
              fail();
            }
          : fail,
      ),
    ).rejects.toBe(failure);
    await vi.waitFor(() => expect(client.activeSubscriptionCount).toBe(0));
  } finally {
    await client.dispose();
  }
});

it('normalizes empty selectors and forgets only missing terminal records after a scan', async () => {
  let id = '';
  let present = true;
  const { factory, hubs } = hubFactory((h) => {
    h.onInvoke = async (_, method, args) => {
      if (method === 'Unsubscribe') return true;
      id = (args[0] as { subscriptionId: string }).subscriptionId;
      return { subscriptionId: id, gatewaySessionId: 'session-1', generation: '1', accepted: true };
    };
  });
  const terminal = wire.details['succeeded'];
  const client = new CommunicationClient({
    baseUrl,
    hubConnectionFactory: factory,
    fetch: async (url) => {
      if (url.endsWith('system/info')) return Response.json(systemInfo());
      if (url.endsWith('/requests'))
        return Response.json({ items: present ? [{ ...terminal, hasResult: true }] : [], hasMore: false });
      return Response.json(terminal);
    },
  });
  await client.connect();
  const seen: string[] = [];
  try {
    const watch = await client.watchRequests({ requestIds: [], all: true }, (d) => {
      seen.push(d.requestId);
    });
    expect(seen).toEqual(['req-0001']);
    hubs[0]?.simulateReconnecting();
    present = false;
    hubs[0]?.simulateReconnected();
    await vi.waitFor(() => expect(watch.state).toBe('live'));
    present = true;
    hubs[0]?.emit('RequestChanged', { ...wire.requestChanged, subscriptionId: id });
    await vi.waitFor(() => expect(seen).toEqual(['req-0001', 'req-0001']));
  } finally {
    await client.dispose();
  }
});

/** An `{ all: true }` watch about to complete 500 requests, whose records retention then purges. */
async function connectedDashboard(listing: (attempt: number) => Response) {
  let subscriptionId = '';
  let listings = 0;
  const { factory, hubs } = hubFactory((h) => {
    h.onInvoke = async (_, method, args) => {
      if (method === 'Unsubscribe') return true;
      subscriptionId = (args[0] as { subscriptionId: string }).subscriptionId;
      return { subscriptionId, gatewaySessionId: 'session-1', generation: '1', accepted: true };
    };
  });
  const client = new CommunicationClient({
    baseUrl,
    hubConnectionFactory: factory,
    // One transport attempt per read, so every listing fetch below is one attempt of the watch.
    retry: { maxAttempts: 1 },
    fetch: async (url) => {
      if (url.endsWith('system/info')) return Response.json(systemInfo());
      // The first listing is the scan made on registration; later ones are numbered from 1.
      if (url.endsWith('/requests'))
        return ++listings === 1 ? Response.json({ items: [], hasMore: false }) : listing(listings - 1);
      return Response.json({ ...wire.details['succeeded'], requestId: url.slice(url.lastIndexOf('/') + 1) });
    },
  });
  await client.connect();
  const seen: string[] = [];
  const watch = await client.watchRequests({ all: true }, (d) => {
    seen.push(d.requestId);
  });
  const notify = (requestId: string, sequence: number) =>
    hubs[0]?.emit('RequestChanged', {
      ...wire.requestChanged,
      subscriptionId,
      requestId,
      batchSequence: String(sequence),
    });
  return {
    client,
    watch,
    notify,
    listings: () => listings,
    deliveries: (requestId: string) => seen.filter((id) => id === requestId).length,
    async complete500() {
      for (let i = 1; i < 500; i++) notify(`done-${i}`, i);
      await vi.waitFor(() => expect(seen).toHaveLength(499), { interval: 1 });
      expect(listings).toBe(1);
      notify('done-500', 500);
    },
  };
}
const purged = () => Response.json({ items: [], hasMore: false });
const unavailable = () => Response.json({ title: 'unavailable' }, { status: 503 });
const lost = (): Response => {
  throw new Error('lost');
};
/** Response bodies still resolve: only the timers behind backoff and timeouts are faked. */
const fakeTimers = () => vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });

it('prunes purged terminal records after 500 completions on a continuously connected watch', async () => {
  const run = await connectedDashboard(purged);
  try {
    await run.complete500();
    await vi.waitFor(() => expect(run.listings()).toBe(2));
    await vi.waitFor(() => {
      run.notify('done-1', 501);
      expect(run.deliveries('done-1')).toBe(2);
    });
  } finally {
    await run.client.dispose();
  }
});

it.each([
  ['an unavailable gateway', unavailable],
  ['a lost connection', lost],
])('retries a periodic scan with backoff after %s', async (_, failure) => {
  const run = await connectedDashboard((attempt) => (attempt < 3 ? failure() : purged()));
  fakeTimers();
  try {
    await run.complete500();
    await vi.advanceTimersByTimeAsync(99);
    expect(run.listings()).toBe(2);
    await vi.advanceTimersByTimeAsync(1);
    expect(run.listings()).toBe(3);
    await vi.advanceTimersByTimeAsync(199);
    expect(run.listings()).toBe(3);
    await vi.advanceTimersByTimeAsync(1);
    expect(run.listings()).toBe(4);
    expect(run.watch.state).toBe('live');
    run.notify('done-1', 501);
    await vi.advanceTimersByTimeAsync(0);
    expect(run.deliveries('done-1')).toBe(2);
  } finally {
    vi.useRealTimers();
    await run.client.dispose();
  }
});

it.each([
  { status: 503, attempts: 3 },
  { status: 400, attempts: 1 },
])('faults with a typed error after $attempts periodic scan attempts answering $status', async (expected) => {
  const run = await connectedDashboard(() => Response.json({ title: 'refused' }, { status: expected.status }));
  fakeTimers();
  try {
    await run.complete500();
    await vi.advanceTimersByTimeAsync(10_000);
    expect(run.watch.state).toBe('faulted');
    expect(run.watch.error).toBeInstanceOf(MoavApiError);
    expect(run.watch.error).toMatchObject({ status: expected.status });
    expect(run.listings()).toBe(1 + expected.attempts);
  } finally {
    vi.useRealTimers();
    await run.client.dispose();
  }
});

it('stops retrying a periodic scan when the watch is disposed', async () => {
  const run = await connectedDashboard(unavailable);
  fakeTimers();
  try {
    await run.complete500();
    await vi.advanceTimersByTimeAsync(0);
    await run.watch.dispose();
    await vi.advanceTimersByTimeAsync(10_000);
    expect(run.listings()).toBe(2);
    expect(run.watch.state).toBe('closed');
  } finally {
    vi.useRealTimers();
    await run.client.dispose();
  }
});
