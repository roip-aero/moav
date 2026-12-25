import type * as Sdk from '@moav/client';
import type { CatalogManifest, StreamKey } from '@moav/client';
import { createPinia, setActivePinia } from 'pinia';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { useInvestigationStore } from '../../src/stores/investigation';
import { useSessionStore } from '../../src/stores/session';
import { CATALOG } from '../catalog-fixture';
import { FakeClient, lastClient, settle } from './fake-client';

vi.mock('@moav/client', async (importOriginal) => ({
  ...(await importOriginal<typeof Sdk>()),
  CommunicationClient: (await import('./fake-client')).FakeClient,
}));

const DEPTH_E1: StreamKey = { providerId: 'p.one', entityId: 'e1', signalId: 'depth' };
const DEPTH_E2: StreamKey = { providerId: 'p.one', entityId: 'e2', signalId: 'depth' };
const SPEED: StreamKey = { providerId: 'p.two', signalId: 'speed' };
const INTERVAL = { from: '2026-01-01T00:00:00Z', to: '2026-01-01T00:05:00Z' };

function revised(change: Partial<CatalogManifest>): CatalogManifest {
  return { ...CATALOG, revision: 'test-r2', ...change };
}

describe('investigation store', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    FakeClient.instances.length = 0;
  });

  it('sets the members it is given and keeps the others', () => {
    const store = useInvestigationStore();
    store.set({ streams: [DEPTH_E1, { ...DEPTH_E1 }, SPEED], interval: INTERVAL });
    expect(store.streams).toEqual([DEPTH_E1, SPEED]);
    store.set({ observationRef: 'obs-1' });
    expect(store.streams).toEqual([DEPTH_E1, SPEED]);
    expect(store.interval).toEqual(INTERVAL);
    expect(store.observationRef).toBe('obs-1');
    store.set({ interval: null });
    expect(store.interval).toBeNull();
    expect(store.observationRef).toBe('obs-1');
  });

  it.each([
    { from: INTERVAL.to, to: INTERVAL.from },
    { from: INTERVAL.from, to: INTERVAL.from },
    { from: 'yesterday', to: INTERVAL.to },
  ])('rejects the interval %o and changes nothing', (interval) => {
    const store = useInvestigationStore();
    expect(() => store.set({ interval, observationRef: 'obs-1' })).toThrow(RangeError);
    expect(store.interval).toBeNull();
    expect(store.observationRef).toBeNull();
  });

  it('opens a target workspace with a context, and clears everything', () => {
    const store = useInvestigationStore();
    store.open('history', { streams: [SPEED], interval: INTERVAL, observationRef: 'obs-1' });
    expect(store.targetWorkspaceId).toBe('history');
    store.open('history');
    expect(store.openRequests).toBe(2);
    store.clear();
    expect(store.streams).toEqual([]);
    expect(store.interval).toBeNull();
    expect(store.observationRef).toBeNull();
    expect(store.targetWorkspaceId).toBeNull();
  });

  it.each([
    ['the signal is gone', revised({ signals: CATALOG.signals.filter((s) => s.id !== 'depth') }), [SPEED]],
    ['the entity is gone', revised({ entities: CATALOG.entities.filter((e) => e.id !== 'e1') }), [DEPTH_E2, SPEED]],
    [
      'the report is no longer entity-scoped',
      revised({ reports: CATALOG.reports.map((r) => (r.id === 'p.one.report' ? { ...r, entityScoped: false } : r)) }),
      [SPEED],
    ],
  ])('prunes keys when %s in a new catalog revision', async (_name, next, expected) => {
    const store = useInvestigationStore();
    const session = useSessionStore();
    await session.start({ baseUrl: 'http://gateway.test' });
    await settle();
    store.set({ streams: [DEPTH_E1, DEPTH_E2, SPEED], interval: INTERVAL });
    lastClient().catalog = next;
    await session.loadCatalog();
    expect(store.streams).toEqual(expected);
    expect(store.interval).toEqual(INTERVAL);
    await session.stop();
  });
});
