import { readFileSync } from 'node:fs';
import { afterEach, describe, expect, it } from 'vitest';
import {
  CommunicationClient,
  MoavConnectionError,
  MoavDisposedError,
  MoavProtocolError,
  MoavSubscriptionError,
  type SystemHealth,
} from '../src/index.js';
import {
  ack,
  byPath,
  catalogOf,
  FakeFetch,
  type FakeHub,
  hubFactory,
  json,
  KEY,
  systemInfo,
  tick,
} from './helpers/fakes.js';
import { repoRoot } from './helpers/gateway.js';

const fixture = <T = Record<string, unknown>>(name: string): T =>
  JSON.parse(readFileSync(`${repoRoot}contracts/fixtures/health/${name}`, 'utf8')) as T;

const healthy = (status = 'healthy'): SystemHealth => ({
  status,
  components: { provider: 'healthy', history: 'healthy', requests: 'healthy' },
  sources: [],
});

const nth = (items: string[], index: number) => items.at(index) as string;

const clients: CommunicationClient[] = [];
afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose()));
});

/** A connected client over a fake hub that tracks the health registrations the gateway would hold. */
async function connected(rest: () => SystemHealth | Promise<SystemHealth> = () => healthy()) {
  const registrations = new Set<string>();
  const { factory, hubs } = hubFactory((hub) => {
    hub.onInvoke = (_hub, method, args) => {
      if (method === 'SubscribeHealth') {
        const { subscriptionId } = args[0] as { subscriptionId: string };
        registrations.add(subscriptionId);
        return Promise.resolve({ ...ack(subscriptionId), effective: undefined });
      }
      if (method === 'SubscribeSignals') {
        return Promise.resolve(ack((args[0] as { subscriptionId: string }).subscriptionId));
      }
      if (method === 'Unsubscribe') return Promise.resolve(registrations.delete(args[0] as string));
      return Promise.reject(new Error(`unexpected ${method}`));
    };
  });
  let reads = 0;
  const http = new FakeFetch().respond(
    byPath({
      'system/info': json(systemInfo()),
      catalog: json(catalogOf([{ id: KEY.signalId, valueType: 'float64' }])),
      'system/health': async (request) => {
        reads++;
        return json(await rest())(request);
      },
    }),
  );
  const client = new CommunicationClient({
    baseUrl: 'http://gateway',
    fetch: http.fetch,
    hubConnectionFactory: factory,
  });
  clients.push(client);
  await client.connect();
  const hub = hubs[0] as FakeHub;
  const ids = () =>
    hub.invocations
      .filter((i) => i.method === 'SubscribeHealth')
      .map((i) => (i.args[0] as { subscriptionId: string }).subscriptionId);
  const emit = (id: string, health: unknown) =>
    hub.emit('HealthChanged', { gatewaySessionId: 'session-1', generation: '1', subscriptionId: id, health });
  return { client, hub, ids, emit, registrations, reads: () => reads };
}

describe('health reads', () => {
  const read = (body: unknown) => {
    const http = new FakeFetch().respond(json(body));
    const client = new CommunicationClient({ baseUrl: 'http://gateway', fetch: http.fetch });
    clients.push(client);
    return { client, http };
  };

  it('parses the shared fixtures, keeping unknown fields and components', async () => {
    const health = await read(fixture('health.json')).client.getSystemHealth();
    expect(health.status).toBe('degraded');
    expect(health.components).toMatchObject({ provider: 'degraded', history: 'healthy', requests: 'healthy' });
    expect(health.components).toHaveProperty('exampleCache', 'degraded');
    expect(health.sources.map((s) => s.reasonCode)).toEqual([undefined, 'SAMPLE_LINK_LOST']);
    const provider = await read(fixture('provider.json')).client.getProviderStatus();
    expect(provider.adapterInstanceId).toBe('sample-adapter-1');
    const diagnostics = await read(fixture('diagnostics.json')).client.getSystemDiagnostics();
    expect(diagnostics.gateway.accepted).toBe('9007199254740993');
    expect(diagnostics.sources[0]?.emitted).toBe('117');
  });

  it('requests the three system routes', async () => {
    const { client, http } = read(fixture('health.json'));
    await client.getSystemHealth();
    await client.getProviderStatus().catch(() => undefined);
    await client.getSystemDiagnostics().catch(() => undefined);
    expect(http.requests.map((r) => new URL(r.url).pathname)).toEqual([
      '/api/v1/system/health',
      '/api/v1/system/provider',
      '/api/v1/system/diagnostics',
    ]);
  });

  it('rejects the shared invalid bodies', async () => {
    for (const item of fixture<{ name: string; kind: string; body: unknown }[]>('invalid.json')) {
      const { client } = read(item.body);
      const request =
        item.kind === 'health'
          ? client.getSystemHealth()
          : item.kind === 'provider'
            ? client.getProviderStatus()
            : client.getSystemDiagnostics();
      await expect(request, item.name).rejects.toThrow(MoavProtocolError);
    }
  });
});

describe('health subscriptions', () => {
  it('delivers only the acknowledged generation, including events before the reply', async () => {
    const { client, hub, ids, emit } = await connected();
    const invoke = hub.onInvoke;
    if (!invoke) throw new Error('Missing fake hub handler');
    const stale = (subscriptionId: string) =>
      hub.emit('HealthChanged', { ...ack(subscriptionId), generation: '2', health: healthy('obsolete') });
    hub.onInvoke = (source, method, args) => {
      if (method === 'SubscribeHealth') {
        const { subscriptionId } = args[0] as { subscriptionId: string };
        stale(subscriptionId);
        emit(subscriptionId, healthy());
      }
      return invoke(source, method, args);
    };
    const seen: string[] = [];
    const handle = await client.subscribeHealth((health) => void seen.push(health.status));
    await tick();
    stale(nth(ids(), 0));
    await tick();
    expect(seen).toEqual(['healthy']);
    expect(handle.state).toBe('live');
  });

  it.each([{ generation: '0' }, { gatewaySessionId: 'other' }])('rejects an invalid health ack %o', async (change) => {
    const { client, hub } = await connected();
    const invoke = hub.onInvoke;
    if (!invoke) throw new Error('Missing fake hub handler');
    hub.onInvoke = async (source, method, args) => {
      const result = await invoke(source, method, args);
      return method === 'SubscribeHealth' ? { ...(result as object), ...change } : result;
    };
    await expect(client.subscribeHealth(() => undefined)).rejects.toThrow();
  });

  it('delivers changes only, parses the shared envelope and unsubscribes', async () => {
    const { client, ids, emit, registrations } = await connected();
    const seen: SystemHealth[] = [];
    const handle = await client.subscribeHealth((health) => void seen.push(health));
    expect(handle.state).toBe('live');
    const id = nth(ids(), 0);
    emit(id, healthy());
    await tick();
    emit(id, healthy());
    emit(id, { ...healthy(), components: { ...healthy().components, exampleCache: 'degraded' } });
    await tick();
    expect(seen).toHaveLength(1);
    emit(id, healthy('degraded'));
    await tick();
    expect(handle.current?.status).toBe('degraded');
    emit(id, fixture('health-changed.json')['health']);
    await tick();
    expect(handle.current?.status).toBe('healthy');
    expect(seen).toHaveLength(3);
    await handle.unsubscribe();
    await handle.dispose();
    expect(handle.state).toBe('closed');
    await expect(handle.closed).resolves.toEqual({ state: 'closed' });
    expect(registrations.size).toBe(0);
    expect(client.activeSubscriptionCount).toBe(0);
    emit(id, healthy('unhealthy'));
    await tick();
    expect(seen).toHaveLength(3);
  });

  it('keeps other handles and signal subscriptions working when one is disposed or aborted', async () => {
    const { client, hub, ids, emit, registrations } = await connected();
    const seen: string[] = [];
    const first = await client.subscribeHealth(() => undefined);
    const abort = new AbortController();
    const second = await client.subscribeHealth(() => undefined, { signal: abort.signal });
    await client.subscribeHealth((health) => void seen.push(health.status));
    const signals = await client.subscribeSignals({ streams: [KEY] });
    await first.dispose();
    abort.abort();
    await tick();
    expect(second.state).toBe('closed');
    expect([...registrations]).toEqual([ids()[2]]);
    expect(signals.state).not.toBe('closed');
    emit(nth(ids(), 2), healthy('degraded'));
    await tick();
    expect(seen).toEqual(['degraded']);
    expect(hub.invocations.filter((i) => i.method === 'Unsubscribe')).toHaveLength(2);
  });

  it('releases a registration when subscribing is aborted', async () => {
    const { client, registrations } = await connected();
    const abort = new AbortController();
    const pending = client.subscribeHealth(() => undefined, { signal: abort.signal });
    abort.abort(new Error('stop'));
    await expect(pending).rejects.toThrow('stop');
    await tick();
    expect(registrations.size).toBe(0);
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('keeps one waiting state for a slow callback and survives a throwing one', async () => {
    const { client, ids, emit } = await connected();
    let release!: () => void;
    const gate = new Promise<void>((resolve) => (release = resolve));
    const slow: string[] = [];
    const other: string[] = [];
    await client.subscribeHealth(async (health) => {
      slow.push(health.status);
      await gate;
    });
    let thrown = 0;
    const throwing = await client.subscribeHealth(() => {
      thrown++;
      throw new Error('consumer failure');
    });
    await client.subscribeHealth((health) => void other.push(health.status));
    for (let step = 1; step <= 20; step++) {
      for (const id of ids()) emit(id, healthy(`step-${step}`));
      await tick();
    }
    expect(other).toHaveLength(20);
    expect(thrown).toBe(20);
    expect(throwing.state).toBe('live');
    expect(slow).toEqual(['step-1']);
    release();
    await tick();
    expect(slow).toEqual(['step-1', 'step-20']);
  });

  it('restores each handle after reconnect and reconciles through REST without repeating a state', async () => {
    let current = healthy();
    const { client, hub, ids, emit, reads } = await connected(() => current);
    const first: string[] = [];
    const second: string[] = [];
    const one = await client.subscribeHealth((health) => void first.push(health.status));
    await client.subscribeHealth((health) => void second.push(health.status));
    for (const id of ids()) emit(id, healthy());
    await tick();
    expect(reads()).toBe(0);
    hub.simulateReconnecting();
    expect(one.state).toBe('interrupted');
    hub.simulateReconnected();
    await tick(10);
    expect(ids()).toHaveLength(4);
    expect(reads()).toBe(2);
    expect(one.state).toBe('live');
    expect(first).toEqual(['healthy']);
    expect(second).toEqual(['healthy']);

    current = healthy('degraded');
    hub.simulateReconnecting();
    hub.simulateReconnected();
    await tick(10);
    expect(first).toEqual(['healthy', 'degraded']);
    for (const id of ids().slice(-2)) emit(id, current);
    await tick();
    expect(first).toEqual(['healthy', 'degraded']);
    expect(second).toEqual(['healthy', 'degraded']);
  });

  it('drops a REST answer that a newer event overtook', async () => {
    let answer!: (health: SystemHealth) => void;
    const held = new Promise<SystemHealth>((resolve) => (answer = resolve));
    const { client, hub, ids, emit, reads } = await connected(() => held);
    const seen: string[] = [];
    await client.subscribeHealth((health) => void seen.push(health.status));
    hub.simulateReconnecting();
    hub.simulateReconnected();
    await tick(10);
    expect(reads()).toBe(1);
    emit(nth(ids(), -1), healthy('newer'));
    answer(healthy('older'));
    await tick(10);
    expect(seen).toEqual(['newer']);
  });

  it('faults only the handle that received a malformed event', async () => {
    const { client, ids, emit, registrations } = await connected();
    const broken = await client.subscribeHealth(() => undefined);
    const kept = await client.subscribeHealth(() => undefined);
    emit(nth(ids(), 0), { status: 'healthy' });
    await expect(broken.closed).resolves.toMatchObject({ state: 'faulted' });
    expect(broken.error).toBeInstanceOf(MoavProtocolError);
    await tick();
    expect(kept.state).toBe('live');
    expect(registrations.size).toBe(1);
    expect(client.connectionState).toBe('connected');
  });

  it('reports a rejected registration', async () => {
    const { client, hub } = await connected();
    hub.onInvoke = () => Promise.reject(new Error('HubException: LIMIT_EXCEEDED: Health subscription limit reached.'));
    await expect(client.subscribeHealth(() => undefined)).rejects.toMatchObject({ code: 'LIMIT_EXCEEDED' });
    await expect(client.subscribeHealth(() => undefined)).rejects.toThrow(MoavSubscriptionError);
    expect(client.activeSubscriptionCount).toBe(0);
  });

  it('ends handles on disconnect, a closed connection and disposal', async () => {
    const { client } = await connected();
    const closed = await client.subscribeHealth(() => undefined);
    await client.disconnect();
    expect(closed.state).toBe('closed');
    await expect(client.subscribeHealth(() => undefined)).rejects.toThrow(MoavConnectionError);

    await client.connect();
    await client.dispose();
    expect(client.activeSubscriptionCount).toBe(0);
    await expect(client.subscribeHealth(() => undefined)).rejects.toThrow(MoavDisposedError);
    await expect(client.getSystemHealth()).rejects.toThrow(MoavDisposedError);
  });

  it('faults a handle when the connection closes and leaves none behind after disposal', async () => {
    const lost = await connected();
    const handle = await lost.client.subscribeHealth(() => undefined);
    lost.hub.simulateClose(new Error('gone'));
    expect(handle.state).toBe('faulted');
    expect(handle.error).toBeInstanceOf(MoavConnectionError);

    const disposed = await connected();
    const other = await disposed.client.subscribeHealth(() => new Promise<void>(() => undefined));
    disposed.emit(nth(disposed.ids(), 0), healthy());
    await disposed.client.dispose();
    expect(other.state).toBe('closed');
    expect(disposed.client.activeSubscriptionCount).toBe(0);
    // The gateway drops connection-scoped registrations with the stopped connection.
    expect(disposed.hub.state).toBe('Disconnected');
  });
});
