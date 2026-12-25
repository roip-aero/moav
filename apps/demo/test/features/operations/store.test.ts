import { MoavApiError, MoavConnectionError } from '@moav/client';
import type * as Sdk from '@moav/client';
import { createPinia, setActivePinia } from 'pinia';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { keyOf } from '../../../src/features/operations/model';
import { MAX_TRACKED_REQUESTS, TRACK_INTERVAL_MS, useOperationsStore } from '../../../src/features/operations/store';
import { useSessionStore } from '../../../src/stores/session';
import { detail, FakeClient, operation } from './fake-client';

// Only CommunicationClient is replaced; error classes and helpers are real.
vi.mock('@moav/client', async (importOriginal) => ({
  ...(await importOriginal<typeof Sdk>()),
  CommunicationClient: (await import('./fake-client')).FakeClient,
}));

const OPERATION = operation();
const KEY = keyOf(OPERATION);

const settle = (): Promise<unknown> => vi.advanceTimersByTimeAsync(0);

async function open() {
  const session = useSessionStore();
  await session.start({ baseUrl: 'http://gateway.test' });
  const store = useOperationsStore();
  await settle();
  store.select(KEY);
  await settle();
  const client = FakeClient.instances.at(-1) as FakeClient;
  return { session, store, client };
}

describe('operations store', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    setActivePinia(createPinia());
    FakeClient.instances.length = 0;
    FakeClient.operations = [OPERATION, operation({ providerId: 'p.two', id: 'op.other', cancellable: false })];
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('lists operations by source and seeds the editor from the input schema', async () => {
    const { store } = await open();
    expect(store.groups.map((g) => [g.providerId, g.operations.length])).toEqual([
      ['p.one', 1],
      ['p.two', 1],
    ]);
    expect(JSON.parse(store.drafts[KEY]?.text ?? '')).toEqual({ amount: 1, label: 'x' });
  });

  it('does not submit an input the schema rejects', async () => {
    const { store, client } = await open();
    store.edit(KEY, '{"amount": 10, "label": "x"}');
    expect(store.inspect(OPERATION).violations).toEqual([{ path: '/amount', keyword: 'maximum' }]);
    await store.submit(OPERATION);
    expect(client.submit).not.toHaveBeenCalled();
  });

  it('shows the durable request id at once', async () => {
    const { store, client } = await open();
    client.getRequest.mockImplementation(() => new Promise(() => undefined));
    await store.submit(OPERATION);
    expect(store.submissions[KEY]).toEqual({ kind: 'accepted', requestId: 'r1', replayed: false });
    expect(store.requests.map((r) => [r.requestId, r.status])).toEqual([['r1', 'accepted']]);
    expect(store.selectedRequestId).toBe('r1');
    expect(client.watches[0]?.filter).toEqual({ correlationIds: [store.correlationId] });
    expect(client.submitted[0]?.correlationId).toBe(store.correlationId);
  });

  it('retries an ambiguous failure with the same key and gives an edited input a new one', async () => {
    const { store, client } = await open();
    client.failures = [new MoavConnectionError('network'), new MoavApiError(500, undefined)];
    await store.submit(OPERATION);
    expect(store.submissions[KEY]?.kind).toBe('unconfirmed');
    expect(store.isRetry(OPERATION)).toBe(true);
    // Formatting alone is the same input.
    store.edit(KEY, '{"label":"x","amount":1}');
    await store.submit(OPERATION);
    const [first, second] = client.submitted;
    expect(second?.idempotencyKey).toBe(first?.idempotencyKey);

    store.edit(KEY, '{"amount": 2, "label": "x"}');
    expect(store.isRetry(OPERATION)).toBe(false);
    await store.submit(OPERATION);
    expect(client.submitted[2]?.idempotencyKey).not.toBe(first?.idempotencyKey);
    expect(store.submissions[KEY]?.kind).toBe('accepted');

    // A deliberate second submission after acceptance is new work.
    await store.submit(OPERATION);
    expect(client.submitted[3]?.idempotencyKey).not.toBe(client.submitted[2]?.idempotencyKey);
  });

  it('shows a rejection and does not reuse its key', async () => {
    const { store, client } = await open();
    client.failures = [new MoavApiError(422, undefined)];
    await store.submit(OPERATION);
    expect(store.submissions[KEY]?.kind).toBe('rejected');
    expect(store.requests).toEqual([]);
    await store.submit(OPERATION);
    expect(client.submitted[1]?.idempotencyKey).not.toBe(client.submitted[0]?.idempotencyKey);
  });

  it('follows the watch by revision and reloads the event log', async () => {
    const { store, client } = await open();
    await store.submit(OPERATION);
    await settle();
    const watch = client.watches[0];
    watch?.emit(detail('r1', 'running', 3, { progress: { percent: 40 } }));
    watch?.emit(detail('r1', 'accepted', 1));
    expect(store.requests[0]?.status).toBe('running');
    expect(store.requests[0]?.detail?.progress?.percent).toBe(40);
    const loads = client.getRequestEvents.mock.calls.length;
    watch?.emit(detail('r1', 'succeeded', 4));
    await settle();
    expect(client.getRequestEvents.mock.calls.length).toBeGreaterThan(loads);
    expect(store.requests[0]?.status).toBe('succeeded');
  });

  it('offers cancel only for cancellable unfinished requests', async () => {
    const { store, client } = await open();
    await store.submit(OPERATION);
    await settle();
    const request = () => {
      const [first] = store.requests;
      if (!first) throw new Error('no request');
      return first;
    };
    expect(store.canCancel(request())).toBe(true);
    expect(store.canCancel({ ...request(), providerId: 'p.two', operationId: 'op.other' })).toBe(false);
    expect(store.canCancel({ ...request(), operationId: 'op.unknown' })).toBe(false);
    await store.cancel('r1');
    expect(request().status).toBe('cancellationRequested');
    client.watches[0]?.emit(detail('r1', 'cancelled', 6));
    expect(store.canCancel(request())).toBe(false);
    await store.cancel('r1');
    expect(client.cancelRequest).toHaveBeenCalledTimes(1);
  });

  it('reads unfinished requests again after a reconnect', async () => {
    const { store, client } = await open();
    await store.submit(OPERATION);
    await settle();
    client.move('reconnecting');
    client.details.set('r1', detail('r1', 'timedOut', 4));
    client.move('connected');
    await settle();
    expect(store.requests[0]?.status).toBe('timedOut');
  });

  it('replaces a faulted watch and reconciles', async () => {
    const { store, client } = await open();
    await store.submit(OPERATION);
    await settle();
    const [first] = client.watches;
    if (!first) throw new Error('no watch');
    first.state = 'faulted';
    client.details.set('r1', detail('r1', 'succeeded', 4));
    await vi.advanceTimersByTimeAsync(TRACK_INTERVAL_MS);
    expect(client.watches).toHaveLength(2);
    expect(first.dispose).toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(TRACK_INTERVAL_MS);
    expect(store.requests[0]?.status).toBe('succeeded');
  });

  it('bounds the list and counts what it left out', async () => {
    const { store, client } = await open();
    const watch = client.watches[0];
    watch?.emit(detail('active', 'running', 2, { acceptedAt: '2026-01-01T00:00:00Z' }));
    for (let i = 0; i < MAX_TRACKED_REQUESTS + 4; i++) watch?.emit(detail(`done-${i}`, 'succeeded', 3));
    expect(store.requests).toHaveLength(MAX_TRACKED_REQUESTS);
    expect(store.dropped).toBe(5);
    expect(store.requests.some((r) => r.requestId === 'active')).toBe(true);
  });

  it('keeps one watch while tracking and releases it on stop', async () => {
    const { session, client } = await open();
    await vi.advanceTimersByTimeAsync(TRACK_INTERVAL_MS * 3);
    expect(client.watches).toHaveLength(1);
    await session.stop();
    expect(client.watches[0]?.dispose).toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(TRACK_INTERVAL_MS * 3);
    expect(client.watches).toHaveLength(1);
  });
});
