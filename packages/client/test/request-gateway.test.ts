import { it, expect, vi } from 'vitest';
import { CommunicationClient, createSignalRConnection } from '../src/index.js';
import { startGateway } from './helpers/gateway.js';

it.skipIf(process.env['MOAV_SKIP_INTEGRATION'] === '1')(
  'replays a dropped 202 once and isolates all three watch filters on one connection',
  async () => {
    const gateway = await startGateway(90000, true);
    const factory = vi.fn(createSignalRConnection);
    const ids: string[] = [];
    const client = new CommunicationClient({
      baseUrl: gateway.baseUrl,
      hubConnectionFactory: factory,
      fetch: async (url, init) => {
        const response = await fetch(url, init);
        if (response.status === 202) {
          ids.push(((await response.clone().json()) as { requestId: string }).requestId);
          if (ids.length === 1) throw new Error('lost receipt');
        }
        return response;
      },
    });
    try {
      await client.connect();
      const op = (await client.getOperations({ search: 'run-steps' })).items[0];
      if (!op) throw new Error('Missing synthetic operation');
      expect(await client.getOperation(op.id)).toEqual(op);
      const all: string[] = [],
        corr: string[] = [],
        single: string[] = [];
      const a = await client.watchRequests({ requestIds: [], all: true }, (d) => {
        all.push(d.requestId);
      });
      const b = await client.watchRequests({ correlationIds: ['one'] }, (d) => {
        corr.push(d.requestId);
      });
      const h = await client.submit({
        providerId: op.providerId,
        operationId: op.id,
        operationVersion: op.version,
        input: { steps: 10, stepMs: 1000 },
        idempotencyKey: 'first',
        correlationId: 'one',
      });
      expect(ids).toEqual([h.requestId, h.requestId]);
      expect(h.accepted.replayed).toBe(true);
      const c = await client.watchRequests({ requestIds: [h.requestId] }, (d) => {
        single.push(d.status);
      });
      await vi.waitFor(() => expect(corr).toContain(h.requestId));
      const other = await client.execute({
        providerId: op.providerId,
        operationId: 'a.acknowledge',
        operationVersion: 1,
        input: {},
        idempotencyKey: 'other',
        correlationId: 'two',
      });
      await vi.waitFor(() => expect(all).toContain(other.requestId));
      expect(corr).not.toContain(other.requestId);
      await b.dispose();
      const count = corr.length;
      await h.cancel();
      expect((await h.wait()).status).toBe('cancelled');
      await vi.waitFor(() => expect(single).toContain('cancelled'));
      expect(single).not.toContain('succeeded');
      expect(corr).toHaveLength(count);
      expect((await client.listRequests({ correlationId: 'one' })).items).toHaveLength(1);
      expect(
        (await client.getRequestEvents(h.requestId)).items.filter((e) => e.status === 'running' && !e.progress),
      ).toHaveLength(1);
      expect(gateway.invocations().filter((id) => id === h.requestId)).toHaveLength(1);
      expect(factory).toHaveBeenCalledTimes(1);
      await Promise.all([a.dispose(), c.dispose()]);
      expect(client.activeSubscriptionCount).toBe(0);
    } finally {
      await client.dispose();
      await gateway.stop();
    }
  },
  120000,
);
