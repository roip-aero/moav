import { MoavApiError, MoavConnectionError } from '@moav/client';
import type * as Sdk from '@moav/client';
import { createPinia, setActivePinia } from 'pinia';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { useSourcesStore } from '../../../src/features/sources/store';
import { useSessionStore } from '../../../src/stores/session';
import { TIMELINE_LIMIT, useTimelineStore } from '../../../src/stores/timeline';
import { observation } from '../../catalog-fixture';
import { FakeClient, lastClient, origin } from './fake-client';

vi.mock('@moav/client', async (importOriginal) => ({
  ...(await importOriginal<typeof Sdk>()),
  CommunicationClient: (await import('./fake-client')).FakeClient,
}));

const flush = () => vi.advanceTimersByTimeAsync(300);

async function opened() {
  const session = useSessionStore();
  const store = useSourcesStore();
  await session.start({ baseUrl: 'http://gateway.test' });
  store.activate();
  await flush();
  return { session, store, client: lastClient() };
}

type Store = ReturnType<typeof useSourcesStore>;

function defined<T>(value: T | undefined): T {
  if (value === undefined) throw new Error('Expected a value.');
  return value;
}

const card = (store: Store, providerId: string) => defined(store.cards.find((c) => c.providerId === providerId));
const control = (store: Store, kind: string) => defined(card(store, 'p.one').controls.find((c) => c.kind === kind));
const lastRequest = (store: Store) => defined(card(store, 'p.one').requests[0]);
const handleOf = (client: FakeClient, index = 0) => defined(client.handles[index]);
const kinds = (store: Store) => store.timeline.map((e) => e.kind);

/** Pushes a health report in which source two is interrupted. */
function interruptTwo(client: FakeClient): void {
  defined(client.healthListeners[0])({
    status: 'degraded',
    components: { provider: 'degraded', history: 'healthy', requests: 'healthy' },
    sources: [origin('p.one'), origin('p.two', 'reconnecting', 'unavailable', 5)],
  });
}

describe('sources store', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    setActivePinia(createPinia());
    FakeClient.instances.length = 0;
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it('has one card per discovered source, with controls only where capabilities are declared', async () => {
    const { store } = await opened();
    expect(store.cards.map((c) => c.providerId)).toEqual(['p.one', 'p.two']);
    expect(card(store, 'p.one').controls.map((c) => c.kind)).toEqual(['pause', 'speed', 'scenario', 'statistics']);
    expect(control(store, 'speed').fields?.map((f) => f.name)).toEqual(['multiplier']);
    expect(control(store, 'scenario').fields?.[0]?.choices).toEqual(['calm', 'rough']);
    expect(card(store, 'p.two').controls).toEqual([]);
  });

  it('shows pushed health changes on the affected source only', async () => {
    const { store, client } = await opened();
    interruptTwo(client);
    await flush();
    expect(card(store, 'p.two').state.kind).toBe('interrupted');
    expect(card(store, 'p.one').state.kind).toBe('active');
    expect(kinds(store)).toContain('source');
  });

  it('keeps the newest known state while the connection is away', async () => {
    const { store, client } = await opened();
    interruptTwo(client);
    await flush();
    client.move('reconnecting');
    await flush();
    expect(card(store, 'p.two').state.kind).toBe('interrupted');
    expect(store.timeline.filter((e) => e.kind === 'source')).toHaveLength(1);
  });

  it('keeps provider counts per source and gateway counts apart', async () => {
    const { store } = await opened();
    expect(card(store, 'p.one').counts?.attempted).toBe('50');
    expect(card(store, 'p.two').counts).toBeUndefined();
    expect(store.gatewayCounts?.accepted).toBe('40');
  });

  it('submits to the named source only, under the schema member name, and reports the outcome', async () => {
    const { store, client } = await opened();
    await store.run('p.one', control(store, 'speed'), { multiplier: '2' });
    expect(client.submitted).toHaveLength(1);
    expect(client.submitted[0]).toMatchObject({
      providerId: 'p.one',
      operationId: 'one.speed',
      operationVersion: 1,
      input: { multiplier: 2 },
    });
    expect(client.submitted[0]?.idempotencyKey).toBeTruthy();
    expect(lastRequest(store)).toMatchObject({ status: 'succeeded', requestId: 'req-1', error: null });
    expect(card(store, 'p.two').requests).toEqual([]);
  });

  it('shows invalid input, rejection and failure without sending anything elsewhere', async () => {
    const { store, client } = await opened();
    await store.run('p.one', control(store, 'scenario'), { scenario: '' });
    expect(client.submit).not.toHaveBeenCalled();
    expect(lastRequest(store)).toMatchObject({ status: 'invalid input' });

    client.submitErrors.push(
      new MoavApiError(
        503,
        { code: 'PROVIDER_UNAVAILABLE', detail: 'The provider is unavailable.' },
        'The provider is unavailable.',
      ),
    );
    await store.run('p.one', control(store, 'pause'), {});
    expect(lastRequest(store)).toMatchObject({ status: 'rejected' });
    expect(lastRequest(store).error).toContain('unavailable');

    client.outcome = { status: 'failed', outcome: { error: { code: 'X', message: 'It broke.' } } } as never;
    await store.run('p.one', control(store, 'pause'), {});
    expect(lastRequest(store)).toMatchObject({ status: 'failed', error: 'X: It broke.' });
  });

  it('does not call a server error a rejection, and lets an unknown outcome be checked again', async () => {
    const { store, client } = await opened();
    client.submitErrors.push(new MoavApiError(500, undefined, 'Server error.'));
    await store.run('p.one', control(store, 'pause'), {});
    expect(lastRequest(store)).toMatchObject({ status: 'not confirmed' });

    client.outcome = new MoavConnectionError('lost');
    await store.run('p.one', control(store, 'pause'), {});
    await store.revalidate(lastRequest(store));
    expect(lastRequest(store)).toMatchObject({ status: 'succeeded', error: null, open: false });
  });

  it('revalidates a request whose status was lost, once reconnected', async () => {
    const { store, client } = await opened();
    client.outcome = new MoavConnectionError('lost');
    await store.run('p.one', control(store, 'pause'), {});
    expect(lastRequest(store)).toMatchObject({ status: 'accepted' });
    expect(lastRequest(store).error).toContain('unknown');
    client.move('reconnecting');
    await flush();
    client.move('connected');
    await flush();
    expect(client.getRequest).toHaveBeenCalledWith('req-1');
    expect(lastRequest(store)).toMatchObject({ status: 'succeeded', error: null });
    expect(store.timeline.some((e) => e.text.includes('req-1'))).toBe(true);
  });

  it('records disconnect, reconnect, handle revalidation and backfill', async () => {
    const { store, client } = await opened();
    const handle = handleOf(client);
    expect(handle.options.recovery).toMatchObject({ mode: 'historicalBackfill' });
    client.move('reconnecting');
    handle.state = 'interrupted';
    await flush();
    client.move('connected');
    handle.emit([observation({ providerId: 'p.one', entityId: 'e1', signalId: 'depth' }, '1')], true);
    handle.state = 'live';
    handle.recoveries = 1;
    await flush();
    expect(kinds(store)).toEqual(expect.arrayContaining(['disconnect', 'reconnect', 'revalidation', 'backfill']));
    expect(kinds(store)).not.toContain('gap');
    expect(store.timeline.find((e) => e.kind === 'backfill')?.text).toContain('1 ');
  });

  it('records an explicit gap when recovery is incomplete or batches are lost', async () => {
    const { store, client } = await opened();
    const first = handleOf(client, 0);
    first.recoveries = 1;
    first.recoveryError = new Error('retention passed');
    handleOf(client, 1).discontinuities = 1;
    await flush();
    const gaps = store.timeline.filter((e) => e.kind === 'gap');
    expect(gaps.map((g) => g.source).sort()).toEqual(['Source one', 'Source two']);
    expect(gaps.some((g) => g.text.includes('retention passed'))).toBe(true);
  });

  it('resubscribes after a lost handle and says what was not recovered', async () => {
    const { store, client } = await opened();
    const count = client.handles.length;
    handleOf(client).end({ state: 'faulted', error: new Error('delivery lost') });
    await flush();
    expect(client.handles).toHaveLength(count + 1);
    expect(kinds(store)).toEqual(expect.arrayContaining(['gap', 'revalidation']));
  });

  it('bounds the timeline and releases its subscriptions when left', async () => {
    const { store, client } = await opened();
    for (let i = 0; i < TIMELINE_LIMIT + 1; i++) {
      handleOf(client).discontinuities++;
      await vi.advanceTimersByTimeAsync(250);
    }
    expect(store.timeline).toHaveLength(TIMELINE_LIMIT);
    await store.deactivate();
    expect(client.handles.every((h) => h.ended)).toBe(true);
  });

  it('has recorded an interruption that happened before Sources was first opened', async () => {
    const session = useSessionStore();
    useTimelineStore();
    await session.start({ baseUrl: 'http://gateway.test' });
    const client = lastClient();
    await flush();
    client.move('reconnecting');
    await flush();
    client.move('connected');
    await flush();
    const store = useSourcesStore();
    expect(kinds(store)).toEqual(['reconnect', 'disconnect']);
    // Nothing was subscribed, so it cannot be said that nothing was missed.
    expect(store.timeline[0]?.text).toContain('not checked');
  });

  it('says so when it is left during an outage, before recovery could be seen', async () => {
    const { store, client } = await opened();
    client.move('reconnecting');
    await flush();
    await store.deactivate();
    expect(store.timeline[0]).toMatchObject({ kind: 'gap' });
    expect(store.timeline[0]?.text).toContain('not checked');
  });

  it('follows a request that is still running after a reconnect to its outcome', async () => {
    const { store, client } = await opened();
    client.outcome = new MoavConnectionError('lost');
    await store.run('p.one', control(store, 'pause'), {});
    client.getRequest.mockResolvedValueOnce({ requestId: 'req-1', revision: '2', status: 'running' } as never);
    client.move('reconnecting');
    await flush();
    client.move('connected');
    await flush();
    expect(lastRequest(store)).toMatchObject({ status: 'running', open: true });
    await vi.advanceTimersByTimeAsync(5000);
    expect(lastRequest(store)).toMatchObject({ status: 'succeeded', open: false, error: null });
  });

  it('keeps the input and id of each request, to tell them apart', async () => {
    const { store } = await opened();
    await store.run('p.one', control(store, 'scenario'), { scenario: 'calm' });
    await store.run('p.one', control(store, 'scenario'), { scenario: 'rough' });
    expect(card(store, 'p.one').requests.map((r) => [r.input, r.requestId])).toEqual([
      ['scenario: rough', 'req-2'],
      ['scenario: calm', 'req-1'],
    ]);
  });

  it('warns on the card when it gives up watching a source, and can try again', async () => {
    const { store, client } = await opened();
    const streamsOfOne = () =>
      client.handles.filter((h) => (h.options.streams[0] as { providerId: string }).providerId === 'p.one');
    for (let i = 0; i < 4; i++) {
      defined(streamsOfOne().at(-1)).end({ state: 'faulted', error: new Error('delivery lost') });
      await flush();
    }
    expect(streamsOfOne()).toHaveLength(4);
    expect(card(store, 'p.one').watchError).toContain('delivery lost');
    expect(card(store, 'p.two').watchError).toBeNull();
    store.retryWatch('p.one');
    await flush();
    expect(streamsOfOne()).toHaveLength(5);
    expect(card(store, 'p.one').watchError).toBeNull();
  });
});
