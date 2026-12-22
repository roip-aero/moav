import { CommunicationClient } from '@moav/client';
import assert from 'node:assert/strict';

const baseUrl = process.argv[2];
const client = new CommunicationClient({ baseUrl });
const stream = { providerId: 'demo.uav-a', entityId: 'unit-a', signalId: 'a.level' };

try {
  await client.connect();
  const handle = await client.subscribeSignals({ streams: [stream], delivery: 'everyObservation' });
  const observation =
    process.env.MOAV_SMOKE_BROWSER === '1'
      ? await checkDemo(handle)
      : await new Promise((resolve) => {
          handle.onBatch(({ observations }) => resolve(observations[0]));
        });
  await handle.dispose();
  console.log(JSON.stringify(observation));
} finally {
  await client.dispose();
}

async function checkDemo(handle) {
  const seen = new Map();
  handle.onBatch(({ observations }) => {
    for (const item of observations) seen.set(item.ingestionSequence, item);
  });

  const { chromium, expect } = await import('@playwright/test');
  const { createServer } = await import('vite');
  process.env.MOAV_GATEWAY_URL = baseUrl;
  const server = await createServer({ root: 'apps/demo', logLevel: 'silent', server: { port: 0 } });
  try {
    await server.listen();
    const browser = await chromium.launch(process.platform === 'win32' ? { channel: 'msedge' } : {});
    try {
      const page = await browser.newPage();
      await page.goto(server.resolvedUrls.local[0]);
      const catalog = await client.getCatalog();
      const entity = catalog.entities.find((e) => e.id === stream.entityId);
      const signal = catalog.signals.find((s) => s.id === stream.signalId);
      await page.getByTestId('entity-select').click();
      await page.getByRole('option', { name: entity.displayName, exact: true }).click();
      await page.getByTestId('signal-select').click();
      await page.getByRole('option', { name: `${signal.displayName} (${signal.unit})`, exact: true }).click();
      await page.getByTestId('ingestion-sequence').waitFor();

      // Read one rendered frame atomically. The browser may be ahead of the Node connection.
      const row = await page.locator('tbody').evaluate((table) => {
        const read = (id) => table.querySelector(`[data-testid="${id}"]`).textContent;
        return {
          sequence: read('ingestion-sequence'),
          providerId: read('provider-id'),
          entityId: read('entity-id'),
          signalId: read('signal-id'),
          timestamp: read('source-timestamp'),
          value: read('value'),
        };
      });

      await expect.poll(() => seen.has(row.sequence)).toBe(true);
      const item = seen.get(row.sequence);
      assert.deepEqual(row, {
        sequence: item.ingestionSequence,
        providerId: item.providerId,
        entityId: item.entityId,
        signalId: item.signalId,
        timestamp: item.sourceTimestamp,
        value: `${item.value} ${signal.unit}`,
      });
      console.error('Vue matched ingestion sequence', row.sequence);
      return item;
    } finally {
      await browser.close();
    }
  } finally {
    await server.close();
  }
}
