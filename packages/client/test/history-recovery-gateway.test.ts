// Backfill against the real gateway and its SQLite recorder, between maintenance ticks. Skip with
// MOAV_SKIP_INTEGRATION=1.
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { CommunicationClient } from '../src/index.js';
import type { SignalObservation, StreamKey } from '../src/index.js';
import { backfill } from '../src/recovery.js';
import type { SubscriptionHandle } from '../src/subscription.js';
import { startGateway } from './helpers/gateway.js';
import type { GatewayProcess } from './helpers/gateway.js';

const skip = process.env['MOAV_SKIP_INTEGRATION'] === '1';
const LEVEL: StreamKey = { providerId: 'demo.uav-a', entityId: 'unit-a', signalId: 'a.level' };

describe.skipIf(skip)('backfill against the real recorder', { timeout: 60_000 }, () => {
  let gateway: GatewayProcess | undefined;

  beforeAll(async () => {
    gateway = await startGateway(90_000);
  }, 120_000);
  afterEach(() => vi.restoreAllMocks());
  afterAll(async () => {
    await gateway?.stop();
  }, 30_000);

  it.each([0, 1500])('completes with the client clock %i ms ahead of the gateway', async (ahead) => {
    if (!gateway) throw new Error('gateway not started');
    const client = new CommunicationClient({ baseUrl: gateway.baseUrl, applicationId: 'moav-client-tests' });
    try {
      const real = Date.now.bind(Date);
      vi.spyOn(Date, 'now').mockImplementation(() => real() + ahead);
      const checkpoint = (await client.history.availability()).committedPosition;
      const interruptedAt = Date.now();
      await new Promise((resolve) => setTimeout(resolve, 500));
      const recovered: SignalObservation[] = [];
      const handle = {
        interruptedAt,
        checkpoint,
        selection: { streams: [LEVEL] },
        ack: { effective: { qualityPolicy: 'allObservations' } },
        reports: false,
        droppedBatches: 0,
        discontinuities: 0,
        recovered: (items: SignalObservation[]) => recovered.push(...items),
      };
      const availability = vi.spyOn(client.history, 'availability');

      await backfill(client.history, handle as unknown as SubscriptionHandle, 30_000, new AbortController().signal);

      expect(recovered.length).toBeGreaterThan(0);
      expect(handle.checkpoint).not.toEqual(checkpoint);
      // A range ending ahead of the gateway is unknown until the recorder gets there.
      const statuses = await Promise.all(availability.mock.results.map((r) => r.value as Promise<Coverage>));
      expect(statuses.at(-1)?.receiptCoverage.status).toBe('complete');
      if (ahead) expect(statuses[0]?.receiptCoverage.status).toBe('unknown');
    } finally {
      await client.dispose();
    }
  });
});

interface Coverage {
  readonly receiptCoverage: { readonly status: string };
}
