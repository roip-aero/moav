import { readFileSync } from 'node:fs';
import { it, expect, vi } from 'vitest';
import { CommunicationClient, LosslessNumber, MoavProtocolError } from '../src/index.js';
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
