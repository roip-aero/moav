import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { CommunicationClient, type SystemHealth } from '../src/index.js';
import { startGateway, type GatewayProcess } from './helpers/gateway.js';

const skip = process.env['MOAV_SKIP_INTEGRATION'] === '1';

describe.skipIf(skip)('health against a real gateway', () => {
  let gateway: GatewayProcess;

  beforeAll(async () => {
    gateway = await startGateway();
  }, 120_000);

  afterAll(async () => {
    await gateway?.stop();
  });

  it('reads health, provider and diagnostics and follows a subscription', async () => {
    const client = new CommunicationClient({ baseUrl: gateway.baseUrl });
    try {
      const health = await client.getSystemHealth();
      expect(health.sources.length).toBeGreaterThan(0);
      const provider = await client.getProviderStatus();
      expect(provider.sources.map((s) => s.providerId)).toEqual(health.sources.map((s) => s.providerId));
      expect((await client.getSystemDiagnostics()).gateway.accepted).toMatch(/^\d+$/);

      await client.connect();
      let deliver!: (value: SystemHealth) => void;
      const first = new Promise<SystemHealth>((resolve) => (deliver = resolve));
      const handle = await client.subscribeHealth(deliver);
      expect((await first).components).toEqual(health.components);
      await handle.unsubscribe();
      expect(handle.state).toBe('closed');
      expect(client.activeSubscriptionCount).toBe(0);
    } finally {
      await client.dispose();
    }
  });
});
