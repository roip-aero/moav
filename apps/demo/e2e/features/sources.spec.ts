import type { Locator } from '@playwright/test';
import { A, B, STATION, sourceCard as card, expectAdvance, runScenario as selectScenario } from '../support/demo';
import { expect, expectConnected, test } from '../support/stack';

/** Waits until new observations of the source arrive. */
async function expectData(source: Locator): Promise<void> {
  const cell = source.getByTestId('source-last-data');
  await expect(cell).toContainText(/\d{2}:\d{2}:\d{2}\.\d{3}/);
  await expectAdvance(cell);
}

test('controls one source at a time, shows its status and records recovery', async ({ page, launch }) => {
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/sources`);
  await expectConnected(page);
  const a = card(page, A);
  const b = card(page, B);
  const station = card(page, STATION);
  const banner = page.getByTestId('degraded-banner');
  const timeline = page.getByTestId('timeline-entry');

  await test.step('each discovered source has a card with status, controls and counts', async () => {
    await expect(page.getByTestId('source-card')).toHaveCount(3);
    for (const source of [a, b, station]) {
      await expect(source.getByTestId('source-state')).toHaveText('Active');
      await expect(source.getByTestId('source-connectivity')).toHaveText('connected');
      await expect(source.getByTestId('source-health')).toHaveText('healthy');
      await expect(source.getByTestId('control')).toHaveCount(8);
      await expect(source.getByTestId('provider-counts').locator('[data-count="attempted"]')).toHaveText(/^[\d,]+$/);
      await expectData(source);
    }
    // The gateway counts all sources together, so its counts are shown once.
    await expect(page.getByTestId('gateway-counts').locator('[data-count="accepted"]')).toHaveText(/^[\d,]+$/);
    // The speed member is named by each source's own schema.
    await expect(a.locator('[data-kind="speed"] [data-field="speed"]')).toBeVisible();
    await expect(b.locator('[data-kind="speed"] [data-field="multiplier"]')).toBeVisible();
    await expect(banner).toBeHidden();
  });

  await test.step('an intentional pause is not a degradation', async () => {
    await a.locator('[data-kind="pause"]').getByRole('button').click();
    await expect(a.getByTestId('source-state')).toHaveText('Paused (intentional)');
    await expect(banner).toBeHidden();
    await a.locator('[data-kind="resume"]').getByRole('button').click();
    await expect(a.getByTestId('source-state')).toHaveText('Active');
  });

  await test.step('interrupting B leaves A and the station live', async () => {
    await selectScenario(b, 'interrupted');
    await expect(b.getByTestId('source-state')).toHaveText('Interrupted');
    await expect(b.getByTestId('source-health')).toHaveText('unavailable');
    await expect(a.getByTestId('source-state')).toHaveText('Active');
    await expect(station.getByTestId('source-state')).toHaveText('Active');
    await expectData(a);
    await expectData(station);
    const bName = (await b.getByRole('heading', { level: 2 }).textContent()) ?? '';
    const aName = (await a.getByRole('heading', { level: 2 }).textContent()) ?? '';
    await expect(banner).toContainText(bName);
    await expect(banner).not.toContainText(aName);
    // One banner, naming the source as its card does.
    await expect(banner).toContainText(`${bName} (interrupted)`);
    await expect(banner).not.toContainText(B);
    await expect(page.locator('main .v-alert').filter({ hasText: bName })).toHaveCount(1);

    // The gateway refuses work for a disconnected source, and the refusal is shown on that source.
    await b.locator('[data-kind="pause"]').getByRole('button').click();
    await expect(b.getByTestId('request').first().getByTestId('request-status')).toHaveText('rejected');
    await expect(b.getByTestId('request-error')).toContainText(/unavailable/i);
  });

  await test.step('restoring B clears the degradation and leaves an explicit gap', async () => {
    await selectScenario(b, 'normal');
    await expect(b.getByTestId('source-state')).toHaveText('Active');
    await expect(banner).toBeHidden();
    await expectData(b);
    await expect(timeline.and(page.locator('[data-kind="gap"]')).first()).toContainText('no observations');
  });

  await test.step('cutting the client connection is recorded through to backfill', async () => {
    stack.proxy.cut();
    await expect(timeline.and(page.locator('[data-kind="disconnect"]')).first()).toBeVisible({ timeout: 30_000 });
    await expect(a.getByTestId('source-health')).toContainText('last known');
    stack.proxy.restore();
    await expectConnected(page);
    await expect(timeline.and(page.locator('[data-kind="reconnect"]')).first()).toBeVisible();
    await expect(timeline.and(page.locator('[data-kind="revalidation"]'))).toHaveCount(3, { timeout: 60_000 });
    await expect(timeline.and(page.locator('[data-kind="backfill"]'))).toHaveCount(3, { timeout: 60_000 });
    await expectData(a);
  });

  await test.step('a station scenario changes neither UAV', async () => {
    await selectScenario(station, 'silent');
    await expect(station.getByTestId('source-state')).toHaveText('Silent (unexpected)');
    for (const uav of [a, b]) {
      await expect(uav.getByTestId('source-state')).toHaveText('Active');
      await expectData(uav);
    }
    // The gateway's ledger is the authority on what was sent where.
    const response = await fetch(`${stack.gateway.url}/api/v1/requests?limit=100`);
    const { items } = (await response.json()) as { items: { providerId: string; operationId: string }[] };
    const scenarios = items.filter((r) => r.operationId.endsWith('.sim.scenario')).map((r) => r.providerId);
    expect(scenarios.sort()).toEqual([STATION, B, B].sort());
    await selectScenario(station, 'normal');
  });

  await test.step('statistics are a request with a shown result', async () => {
    await station.locator('[data-kind="statistics"]').getByRole('button').click();
    const request = station.getByTestId('request').first();
    await expect(request.getByTestId('request-status')).toHaveText('succeeded');
    await expect(request.getByTestId('request-result')).toContainText('"emitted"');
  });

  await test.step('the page does not scroll sideways on a phone', async () => {
    await page.setViewportSize({ width: 390, height: 844 });
    expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  });
});
