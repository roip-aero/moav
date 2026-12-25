import { MoavApiError } from '@moav/client';
import type * as Sdk from '@moav/client';
import type { SystemHealth } from '@moav/client';
import { createPinia, setActivePinia } from 'pinia';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { installPageLifecycle } from '../../src/lifecycle';
import { PROVIDER_START_RETRY_MS, useSessionStore } from '../../src/stores/session';
import { CATALOG } from '../catalog-fixture';
import { FakeClient, lastClient, settle } from './fake-client';

vi.mock('@moav/client', async (importOriginal) => ({
  ...(await importOriginal<typeof Sdk>()),
  CommunicationClient: (await import('./fake-client')).FakeClient,
}));

const OPTIONS = { baseUrl: 'http://gateway.test' };
const HEALTHY: SystemHealth = {
  status: 'healthy',
  components: { provider: 'healthy', history: 'healthy', requests: 'healthy' },
  sources: [],
};

async function started() {
  const session = useSessionStore();
  await session.start(OPTIONS);
  await settle();
  return { session, client: lastClient() };
}

describe('session store', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    FakeClient.instances.length = 0;
  });

  it('owns exactly one client and exposes it with the connection and catalog', async () => {
    const session = useSessionStore();
    expect(session.client()).toBeUndefined();
    expect(session.catalogRevision).toBeNull();
    await Promise.all([session.start(OPTIONS), session.start(OPTIONS)]);
    await settle();
    expect(FakeClient.instances).toHaveLength(1);
    expect(session.client()).toBe(lastClient());
    expect(session.connectionState).toBe('connected');
    expect(session.linkStatus).toBe('connected');
    expect(session.catalogRevision).toBe('test-r1');
    expect(session.catalogCurrent).toBe(true);
  });

  it('asks for the catalog again by itself while the provider of a restarted gateway starts', async () => {
    const { session, client } = await started();
    vi.useFakeTimers();
    try {
      const starting = new MoavApiError(503, { code: 'PROVIDER_UNAVAILABLE' } as never);
      client.getCatalog.mockRejectedValueOnce(starting).mockRejectedValueOnce(starting);
      client.catalog = { ...CATALOG, revision: 'test-r2' };
      const onReady = vi.fn();
      session.extend({ onReady });
      client.move('reconnecting');
      await settle();
      client.move('connected');
      await settle();
      expect(session.catalogError).toContain('PROVIDER_UNAVAILABLE');
      expect(session.catalogCurrent).toBe(false);
      await vi.advanceTimersByTimeAsync(2 * PROVIDER_START_RETRY_MS);
      expect(session.catalogRevision).toBe('test-r2');
      expect(session.catalogError).toBeNull();
      expect(session.catalogCurrent).toBe(true);
      expect(onReady).toHaveBeenCalled();

      // Any other failure waits for the user.
      const calls = client.getCatalog.mock.calls.length;
      client.getCatalog.mockRejectedValueOnce(new MoavApiError(404, undefined));
      await session.retryCatalog();
      await vi.advanceTimersByTimeAsync(5 * PROVIDER_START_RETRY_MS);
      expect(client.getCatalog).toHaveBeenCalledTimes(calls + 1);
    } finally {
      vi.useRealTimers();
    }
  });

  it('changes the epoch on every reconnect', async () => {
    const { session, client } = await started();
    const first = session.epoch;
    expect(first).toBeGreaterThan(0);
    client.move('reconnecting');
    await settle();
    expect(session.epoch).toBe(first);
    client.move('connected');
    await settle();
    expect(session.epoch).toBe(first + 1);
  });

  it('reports health only while connected and keeps one health subscription per connection', async () => {
    const { session, client } = await started();
    expect(session.health).toBeNull();
    client.healthListeners[0]?.(HEALTHY);
    expect(session.health).toEqual(HEALTHY);

    // The SDK restores the watch itself and does not repeat an unchanged state.
    client.move('reconnecting');
    await settle();
    expect(session.health).toBeNull();
    client.move('connected');
    await settle();
    expect(client.subscribeHealth).toHaveBeenCalledTimes(1);
    expect(session.health).toEqual(HEALTHY);

    // A lost connection ends the watch; the next connection opens another.
    const handle = client.healthHandles[0];
    if (handle) handle.state = 'faulted';
    client.move('disconnected');
    await settle();
    await session.reconnect();
    await settle();
    expect(client.subscribeHealth).toHaveBeenCalledTimes(2);
    expect(session.health).toBeNull();
  });

  it('stays usable when the health subscription is refused', async () => {
    const session = useSessionStore();
    const starting = session.start(OPTIONS);
    lastClient().subscribeHealth.mockRejectedValueOnce(new Error('refused'));
    await starting;
    await settle();
    expect(session.linkStatus).toBe('connected');
    expect(session.health).toBeNull();
  });

  it('runs the feature hooks around the client', async () => {
    const session = useSessionStore();
    const calls: string[] = [];
    session.extend({
      onCatalog: (catalog, previous) => calls.push(`catalog ${catalog.revision} after ${previous?.revision ?? '-'}`),
      onReady: () => calls.push('ready'),
      onStopping: async () => {
        calls.push(`stopping, disposed: ${lastClient().dispose.mock.calls.length}`);
        return () => calls.push(`stopped, disposed: ${lastClient().dispose.mock.calls.length}`);
      },
      onResume: () => calls.push('resume'),
    });
    await session.start(OPTIONS);
    await settle();
    expect(calls).toContain('catalog test-r1 after -');
    expect(calls).toContain('ready');
    calls.length = 0;
    await session.stop();
    expect(calls).toEqual(['stopping, disposed: 0', 'stopped, disposed: 1']);
    calls.length = 0;
    await session.resume();
    expect(calls[0]).toBe('resume');
    await session.stop();
  });

  it('disposes the client even when a feature fails to release', async () => {
    const { session, client } = await started();
    session.extend({ onStopping: () => Promise.reject(new Error('release failed')) });
    await session.stop();
    expect(client.dispose).toHaveBeenCalledTimes(1);
    expect(session.connectionState).toBe('disconnected');
  });

  it('disposes every client exactly once across start, stop, resume and page hide and restore', async () => {
    const { session } = await started();
    await Promise.all([session.stop(), session.stop()]);
    await session.resume();
    await settle();

    const page = new EventTarget();
    installPageLifecycle(page, session, OPTIONS);
    for (let i = 0; i < 2; i++) {
      page.dispatchEvent(new Event('pagehide'));
      page.dispatchEvent(Object.assign(new Event('pageshow'), { persisted: true }));
      await settle();
    }
    page.dispatchEvent(new Event('pagehide'));
    await session.stop();

    expect(FakeClient.instances).toHaveLength(4);
    for (const client of FakeClient.instances) {
      expect(client.dispose).toHaveBeenCalledTimes(1);
      expect(client.listeners.size).toBe(0);
    }
    expect(session.client()).toBeUndefined();
  });

  it('keeps the catalog after stop and drops health', async () => {
    const { session, client } = await started();
    client.healthListeners[0]?.(HEALTHY);
    await session.stop();
    expect(session.catalog).toEqual(CATALOG);
    expect(session.health).toBeNull();
    expect(session.catalogCurrent).toBe(false);
  });

  it('clears health and subscribes it again when the health watch ends while connected', async () => {
    vi.useFakeTimers();
    try {
      const { session, client } = await started();
      client.healthListeners[0]?.(HEALTHY);
      expect(session.health).toEqual(HEALTHY);
      client.healthHandles[0]?.end('faulted');
      await settle();
      expect(session.health).toBeNull();
      await vi.advanceTimersByTimeAsync(5000);
      expect(client.subscribeHealth).toHaveBeenCalledTimes(2);
      client.healthListeners[1]?.(HEALTHY);
      expect(session.health).toEqual(HEALTHY);
    } finally {
      vi.useRealTimers();
    }
  });

  it('tries a refused health subscription again while connected', async () => {
    vi.useFakeTimers();
    try {
      const { client } = await started();
      client.subscribeHealth.mockRejectedValueOnce(new Error('refused'));
      client.healthHandles[0]?.end('faulted');
      await vi.advanceTimersByTimeAsync(10_000);
      expect(client.subscribeHealth).toHaveBeenCalledTimes(3);
    } finally {
      vi.useRealTimers();
    }
  });
});
