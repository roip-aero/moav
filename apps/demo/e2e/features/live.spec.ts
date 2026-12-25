import type { Locator, Page } from '@playwright/test';
import { expect, expectConnected, test } from '../support/stack';
import type { Stack } from '../support/stack';

// The tests read the running gateway's catalog to decide what to look for; the application discovers everything itself.
interface Catalog {
  readonly sources: readonly { readonly providerId: string }[];
  readonly entities: readonly { readonly providerId: string; readonly id: string }[];
  readonly reports: readonly { readonly providerId: string; readonly id: string; readonly entityScoped: boolean }[];
  readonly signals: readonly {
    readonly providerId: string;
    readonly id: string;
    readonly valueType: string;
    readonly unit?: string;
    readonly tags: readonly string[];
  }[];
}

async function readCatalog(stack: Stack): Promise<Catalog> {
  const response = await fetch(`${stack.gateway.url}/api/v1/catalog`);
  expect(response.status).toBe(200);
  return (await response.json()) as Catalog;
}

/** One comparable numeric signal of each of the three sources. */
function comparable(catalog: Catalog) {
  return catalog.sources.map(({ providerId }) => {
    const signal = catalog.signals.find(
      (s) => s.providerId === providerId && s.tags.includes('comparable') && /int|float|decimal/.test(s.valueType),
    );
    if (!signal) throw new Error(`Source ${providerId} has no comparable numeric signal.`);
    return signal;
  });
}

function checkbox(page: Page, providerId: string, signalId: string): Locator {
  return page.locator(`input[data-provider="${providerId}"][data-signal="${signalId}"]`).first();
}

function row(page: Page, providerId: string, signalId: string): Locator {
  return page.locator(`[data-testid="stream-row"][data-provider="${providerId}"][data-signal="${signalId}"]`);
}

/** Waits until the cell has shown two different texts. */
async function expectAdvance(cell: Locator): Promise<void> {
  await expect(cell).not.toHaveText('');
  const first = (await cell.textContent()) ?? '';
  await expect(cell).not.toHaveText(first, { timeout: 30_000 });
}

test('subscribes three comparable signals and a report, shows them advancing and removes them all', async ({
  page,
  launch,
}) => {
  const stack = await launch();
  const catalog = await readCatalog(stack);
  const signals = comparable(catalog);
  const report = catalog.reports.find((r) => r.providerId === signals[0]?.providerId);
  if (!report) throw new Error('The first source has no report.');

  await page.goto(stack.app.url);
  await expectConnected(page);
  await expect(page.getByTestId('no-stream')).toContainText('Pick a source');

  await test.step('the tree shows all three origins and is searchable', async () => {
    await expect(page.getByTestId('tree-source')).toHaveCount(3);
    await page.getByTestId('tree-search').locator('input').fill('nothing like this');
    await expect(page.getByTestId('tree-no-match')).toBeVisible();
    await page.getByTestId('tree-search').locator('input').fill('');
  });

  await test.step('three signals advance, each with its unit and quality', async () => {
    for (const s of signals) await checkbox(page, s.providerId, s.id).check();
    await expect(page.getByTestId('stream-row')).toHaveCount(3);
    for (const s of signals) {
      const stream = row(page, s.providerId, s.id);
      await expect(stream.getByTestId('stream-status')).toHaveText('live');
      await expect(stream.getByTestId('unit')).toHaveText(s.unit ?? '');
      await expect(stream.getByTestId('validity')).toHaveText(/^(valid|invalid)$/);
      await expect(stream.getByTestId('availability')).toHaveText(/^(present|null|absent)$/);
      await expect(stream.getByTestId('freshness')).toHaveText(/^(fresh|stale)$/);
      await expect(stream.getByTestId('delivery')).toContainText('every observation');
      await expect(stream.getByTestId('source-timestamp')).toContainText(/\d{2}:\d{2}:\d{2}\.\d{3}|not provided/);
      await expectAdvance(stream.getByTestId('received-timestamp'));
      await expectAdvance(stream.getByTestId('value'));
    }
    const units = new Set(signals.map((s) => s.unit));
    await expect(page.getByTestId('unit-chart')).toHaveCount(units.size);
    await expect(page.getByTestId('chart-series')).toHaveCount(3);
  });

  await test.step('a report subscription shows its latest payload', async () => {
    await page
      .locator(`[data-testid="report-toggle"][data-provider="${report.providerId}"][data-report="${report.id}"]`)
      .first()
      .click();
    const card = page.getByTestId('report-card');
    await expect(card.getByTestId('report-status')).toHaveText('live');
    await expect(card.getByTestId('report-payload')).toContainText('{');
    await expectAdvance(card.getByTestId('report-received'));
  });

  await test.step('a cut connection is shown and delivery recovers', async () => {
    const [first] = signals;
    const stream = row(page, first?.providerId ?? '', first?.id ?? '');
    stack.proxy.cut();
    await expect(stream.getByTestId('stream-status')).toHaveText('interrupted', { timeout: 30_000 });
    stack.proxy.restore();
    await expect(stream.getByTestId('stream-status')).toHaveText('live', { timeout: 60_000 });
    await expectAdvance(stream.getByTestId('received-timestamp'));
  });

  await test.step('the page does not scroll sideways on a phone', async () => {
    await page.setViewportSize({ width: 390, height: 844 });
    expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
    await page.setViewportSize({ width: 1280, height: 720 });
  });

  await test.step('removing everything empties the workspace', async () => {
    await page.getByTestId('remove-all').click();
    await expect(page.getByTestId('stream-row')).toHaveCount(0);
    await expect(page.getByTestId('report-card')).toHaveCount(0);
    await expect(page.getByTestId('no-stream')).toBeVisible();
    for (const s of signals) await expect(checkbox(page, s.providerId, s.id)).not.toBeChecked();
  });
});

test('shows loading and catalog-error states', async ({ page, launch }) => {
  const stack = await launch();
  let answer: () => void = () => undefined;
  const held = new Promise<void>((resolve) => (answer = resolve));
  await page.route('**/api/v1/catalog*', async (route) => {
    await held;
    await route.fulfill({ status: 404 });
  });
  await page.goto(stack.app.url);
  await expect(page.getByTestId('catalog-loading')).toBeVisible();
  answer();
  const error = page.getByTestId('catalog-error');
  await expect(error).toContainText('Catalog unavailable');
  await expect(page.getByTestId('catalog-loading')).toBeHidden();
  await expectConnected(page);
  await page.unroute('**/api/v1/catalog*');
  await error.getByRole('button', { name: 'Retry' }).click();
  await expect(error).toBeHidden();
  await expect(page.getByTestId('discovery-tree')).toBeVisible();
});
