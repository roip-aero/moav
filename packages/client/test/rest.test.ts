import { afterEach, describe, expect, it } from 'vitest';
import {
  CommunicationClient,
  isRetryableStatus,
  MoavApiError,
  MoavCompatibilityError,
  MoavConnectionError,
  MoavDisposedError,
  parseRetryAfter,
} from '../src/index.js';
import type { CommunicationClientOptions } from '../src/index.js';
import { FakeFetch, hang, hubFactory, json, networkError, problem, systemInfo } from './helpers/fakes.js';

const clients: CommunicationClient[] = [];

function client(fake: FakeFetch, options: Partial<CommunicationClientOptions> = {}): CommunicationClient {
  const created = new CommunicationClient({
    baseUrl: 'http://gateway.test/',
    fetch: fake.fetch,
    retry: { baseDelayMs: 1, maxDelayMs: 50 },
    ...options,
  });
  clients.push(created);
  return created;
}

afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.dispose()));
});

const manifest = {
  apiVersion: '1.0',
  revision: 'rev-1',
  adapterInstanceId: 'adapter-1',
  sources: [],
  entities: [],
  reports: [],
  signals: [],
};

describe('REST requests', () => {
  it('builds URLs under /api/v1 and sends the application ID header', async () => {
    const fake = new FakeFetch().respond(json(systemInfo()));
    const info = await client(fake, { applicationId: 'test-app' }).getSystemInfo();
    expect(info.apiVersion).toBe('1.0');
    expect(fake.requests[0]?.url).toBe('http://gateway.test/api/v1/system/info');
    expect(fake.requests[0]?.headers['x-moav-application-id']).toBe('test-app');
  });

  it('omits the application ID header when not configured and rejects unsafe values', () => {
    expect(() => new CommunicationClient({ baseUrl: 'http://x', applicationId: 'bad\nvalue', fetch: fetch })).toThrow(
      TypeError,
    );
    expect(() => new CommunicationClient({ baseUrl: 'http://x', applicationId: '  ', fetch: fetch })).toThrow(
      TypeError,
    );
  });

  it('maps problem responses to MoavApiError with code, traceId and stream rejections', async () => {
    const rejections = [
      { stream: { providerId: 'p.x', signalId: 's.y' }, code: 'UNKNOWN_STREAM', detail: 'not in the catalog' },
    ];
    const fake = new FakeFetch().respond(
      problem(400, {
        code: 'UNKNOWN_STREAM',
        traceId: '00-abc-01',
        detail: '1 of 1 streams are invalid.',
        errors: rejections,
      }),
    );
    const error = await client(fake)
      .queryCurrentSignals([{ providerId: 'p.x', signalId: 's.y' }])
      .catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavApiError);
    const apiError = error as MoavApiError;
    expect(apiError.status).toBe(400);
    expect(apiError.code).toBe('UNKNOWN_STREAM');
    expect(apiError.traceId).toBe('00-abc-01');
    expect(apiError.rejections).toEqual(rejections);
    expect(apiError.message).toContain('1 of 1 streams are invalid.');
    expect(fake.requests).toHaveLength(1);
    expect(fake.requests[0]?.body).toEqual({ streams: [{ providerId: 'p.x', signalId: 's.y' }] });
  });

  it('maps non-JSON error bodies without a code', async () => {
    const fake = new FakeFetch().respond(() => new Response('gateway exploded', { status: 404 }));
    const error = (await client(fake)
      .getSystemInfo()
      .catch((e: unknown) => e)) as MoavApiError;
    expect(error).toBeInstanceOf(MoavApiError);
    expect(error.status).toBe(404);
    expect(error.code).toBeUndefined();
  });
});

describe('retry policy', () => {
  it('classifies retryable statuses', () => {
    for (const status of [408, 429, 500, 502, 503, 504]) {
      expect(isRetryableStatus(status), String(status)).toBe(true);
    }
    for (const status of [400, 401, 403, 404, 409, 422, 501]) {
      expect(isRetryableStatus(status), String(status)).toBe(false);
    }
  });

  it('parses Retry-After seconds and dates', () => {
    expect(parseRetryAfter(null)).toBeUndefined();
    expect(parseRetryAfter('2')).toBe(2000);
    expect(parseRetryAfter('Thu, 01 Jan 2026 00:00:10 GMT', Date.parse('2026-01-01T00:00:00Z'))).toBe(10_000);
    expect(parseRetryAfter('Thu, 01 Jan 2026 00:00:10 GMT', Date.parse('2026-01-02T00:00:00Z'))).toBe(0);
    expect(parseRetryAfter('soon')).toBeUndefined();
  });

  it('retries GET on 5xx and network errors up to three total attempts', async () => {
    const fake = new FakeFetch().respond(
      problem(503, { code: 'PROVIDER_UNAVAILABLE' }),
      networkError(),
      json(systemInfo()),
    );
    const info = await client(fake).getSystemInfo();
    expect(info.gatewaySessionId).toBe('session-1');
    expect(fake.requests).toHaveLength(3);
  });

  it('gives up after three attempts with the last failure', async () => {
    const fake = new FakeFetch().respond(problem(500, { code: 'INTERNAL_ERROR' }));
    const error = await client(fake)
      .getSystemInfo()
      .catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavApiError);
    expect((error as MoavApiError).code).toBe('INTERNAL_ERROR');
    expect(fake.requests).toHaveLength(3);
  });

  it('wraps exhausted network failures in MoavConnectionError', async () => {
    const fake = new FakeFetch().respond(networkError('ECONNREFUSED'));
    const error = await client(fake)
      .getSystemInfo()
      .catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavConnectionError);
    expect((error as Error).message).toContain('ECONNREFUSED');
    expect(fake.requests).toHaveLength(3);
  });

  it.each([400, 404, 409, 501])('does not retry HTTP %i', async (status) => {
    const fake = new FakeFetch().respond(problem(status, { code: 'X_Y' }));
    await expect(client(fake).getSystemInfo()).rejects.toBeInstanceOf(MoavApiError);
    expect(fake.requests).toHaveLength(1);
  });

  it('retries the idempotent current-state query on 408 and 429', async () => {
    const result = {
      gatewaySessionId: 's',
      catalogRevision: 'r',
      items: [{ providerId: 'p.x', signalId: 's.y', freshness: 'fresh', evaluatedAt: '2026-01-01T10:00:01Z' }],
    };
    const fake = new FakeFetch().respond(problem(408, {}), problem(429, {}, { 'Retry-After': '0' }), json(result));
    await expect(client(fake).queryCurrentSignals([{ providerId: 'p.x', signalId: 's.y' }])).resolves.toEqual(result);
    // Three query attempts, then the lazy catalog read for value validation.
    expect(fake.requests.map((r) => r.method)).toEqual(['POST', 'POST', 'POST', 'GET']);
  });

  it('honours Retry-After before the next attempt', async () => {
    const fake = new FakeFetch().respond(problem(503, {}, { 'Retry-After': '1' }), json(systemInfo()));
    const started = Date.now();
    await client(fake, { retry: { baseDelayMs: 1, maxDelayMs: 5_000 } }).getSystemInfo();
    expect(Date.now() - started).toBeGreaterThanOrEqual(950);
    expect(fake.requests).toHaveLength(2);
  });

  it('does not wait for a Retry-After beyond maxDelayMs', async () => {
    const fake = new FakeFetch().respond(problem(503, { code: 'BUSY' }, { 'Retry-After': '120' }), json(systemInfo()));
    await expect(client(fake).getSystemInfo()).rejects.toMatchObject({ status: 503, code: 'BUSY' });
    expect(fake.requests).toHaveLength(1);
  });

  it('respects maxAttempts: 1', async () => {
    const fake = new FakeFetch().respond(problem(503, {}));
    await expect(client(fake, { retry: { maxAttempts: 1 } }).getSystemInfo()).rejects.toBeInstanceOf(MoavApiError);
    expect(fake.requests).toHaveLength(1);
  });

  it('times out a stalled attempt and retries it', async () => {
    const fake = new FakeFetch().respond(hang(), json(systemInfo()));
    await expect(client(fake, { requestTimeoutMs: 50 }).getSystemInfo()).resolves.toMatchObject({ apiVersion: '1.0' });
    expect(fake.requests).toHaveLength(2);
  });

  it('reports a timeout as MoavConnectionError with timedOut', async () => {
    const fake = new FakeFetch().respond(hang());
    const error = await client(fake, { requestTimeoutMs: 20, retry: { maxAttempts: 1 } })
      .getSystemInfo()
      .catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavConnectionError);
    expect((error as MoavConnectionError).timedOut).toBe(true);
  });
});

describe('AbortSignal', () => {
  it('rejects with the abort reason during a request and does not retry', async () => {
    const fake = new FakeFetch().respond(hang());
    const controller = new AbortController();
    const pending = client(fake).getSystemInfo({ signal: controller.signal });
    setTimeout(() => controller.abort(), 10);
    await expect(pending).rejects.toMatchObject({ name: 'AbortError' });
    expect(fake.requests).toHaveLength(1);
  });

  it('rejects immediately for an already aborted signal', async () => {
    const fake = new FakeFetch().respond(json(systemInfo()));
    const reason = new Error('stop');
    await expect(client(fake).getSystemInfo({ signal: AbortSignal.abort(reason) })).rejects.toBe(reason);
    expect(fake.requests).toHaveLength(0);
  });

  it('cancels the backoff between attempts', async () => {
    const fake = new FakeFetch().respond(problem(503, {}), json(systemInfo()));
    const controller = new AbortController();
    const pending = client(fake, { retry: { baseDelayMs: 5_000, maxDelayMs: 5_000 } }).getSystemInfo({
      signal: controller.signal,
    });
    setTimeout(() => controller.abort(), 20);
    await expect(pending).rejects.toMatchObject({ name: 'AbortError' });
    expect(fake.requests).toHaveLength(1);
  });
});

describe('catalog ETag cache', () => {
  it('revalidates with If-None-Match and returns the cached manifest on 304', async () => {
    const fake = new FakeFetch().respond(
      json(manifest, 200, { ETag: '"rev-1"' }),
      () => new Response(null, { status: 304, headers: { ETag: '"rev-1"' } }),
    );
    const c = client(fake);
    const first = await c.getCatalog();
    const second = await c.getCatalog();
    expect(second).toBe(first);
    expect(fake.requests[0]?.headers['if-none-match']).toBeUndefined();
    expect(fake.requests[1]?.headers['if-none-match']).toBe('"rev-1"');
    expect(fake.requests[1]?.url).toBe('http://gateway.test/api/v1/catalog');
  });

  it('caches the full view separately and replaces the cache on a new revision', async () => {
    const full = { ...manifest, schemas: [] };
    const fake = new FakeFetch().respond(
      json(full, 200, { ETag: '"rev-1+full"' }),
      json({ ...manifest, revision: 'rev-2' }, 200, { ETag: '"rev-2"' }),
    );
    const c = client(fake);
    expect((await c.getCatalog({ view: 'full' })).schemas).toEqual([]);
    expect(fake.requests[0]?.url).toBe('http://gateway.test/api/v1/catalog?view=full');
    expect((await c.getCatalog()).revision).toBe('rev-2');
    expect(fake.requests[1]?.headers['if-none-match']).toBeUndefined();
  });
});

describe('paging', () => {
  it('passes providerId, limit and cursor and follows cursors in the iterator', async () => {
    const descriptor = (id: string) => ({ providerId: 'p.x', id, displayName: id });
    const fake = new FakeFetch().respond(
      json({ items: [descriptor('a'), descriptor('b')], nextCursor: 'c1', hasMore: true, revision: 'r' }),
      json({ items: [descriptor('c')], hasMore: false, revision: 'r' }),
    );
    const ids: string[] = [];
    for await (const entity of client(fake).entities({ providerId: 'p.x', pageSize: 2 })) {
      ids.push(entity.id);
    }
    expect(ids).toEqual(['a', 'b', 'c']);
    expect(fake.requests.map((r) => r.url)).toEqual([
      'http://gateway.test/api/v1/entities?providerId=p.x&limit=2',
      'http://gateway.test/api/v1/entities?providerId=p.x&limit=2&cursor=c1',
    ]);
  });

  it('returns single pages for signals and reports', async () => {
    const fake = new FakeFetch().respond(json({ items: [], hasMore: false, revision: 'r' }));
    const c = client(fake);
    await expect(c.getSignals({ cursor: 'opaque' })).resolves.toMatchObject({ hasMore: false });
    await expect(c.getReports()).resolves.toMatchObject({ items: [] });
    expect(fake.requests.map((r) => r.url)).toEqual([
      'http://gateway.test/api/v1/signals?cursor=opaque',
      'http://gateway.test/api/v1/reports',
    ]);
  });
});

describe('lifecycle', () => {
  it('rejects every method after dispose and aborts in-flight requests', async () => {
    const fake = new FakeFetch().respond(hang());
    const c = client(fake);
    const pending = c.getSystemInfo();
    await new Promise((r) => setTimeout(r, 5));
    const first = c.dispose();
    expect(c.dispose()).toBe(first);
    await first;
    await expect(pending).rejects.toBeInstanceOf(MoavDisposedError);
    await expect(c.getCatalog()).rejects.toBeInstanceOf(MoavDisposedError);
    await expect(c.connect()).rejects.toBeInstanceOf(MoavDisposedError);
    await expect(c.subscribeSignals({ streams: [{ providerId: 'p.x', signalId: 's.y' }] })).rejects.toBeInstanceOf(
      MoavDisposedError,
    );
    await expect(c.disconnect()).rejects.toBeInstanceOf(MoavDisposedError);
    expect(c.connectionState).toBe('disposed');
  });

  it('checks API compatibility before opening the real-time connection', async () => {
    const { factory, hubs } = hubFactory();
    const fake = new FakeFetch().respond(json(systemInfo('2.0')));
    const c = client(fake, { hubConnectionFactory: factory });
    const error = await c.connect().catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavCompatibilityError);
    expect((error as MoavCompatibilityError).serverApiVersion).toBe('2.0');
    expect(hubs).toHaveLength(0);
    expect(c.connectionState).toBe('disconnected');
  });

  it('surfaces a gateway without a provider (404 on /api/v1) as MoavApiError on connect', async () => {
    const { factory, hubs } = hubFactory();
    const fake = new FakeFetch().respond(() => new Response(null, { status: 404 }));
    const error = await client(fake, { hubConnectionFactory: factory })
      .connect()
      .catch((e: unknown) => e);
    expect(error).toBeInstanceOf(MoavApiError);
    expect((error as MoavApiError).status).toBe(404);
    expect(hubs).toHaveLength(0);
  });
});
