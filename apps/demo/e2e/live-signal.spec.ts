import { expect, test } from '@playwright/test';
import type { Page } from '@playwright/test';
import { startGateway, startAppServer } from './processes';
import type { OwnedProcess } from './processes';

// The test may use fixture knowledge to decide what to look for; the application itself discovers everything.
const LEVEL_SIGNAL_ID = 'a.level';

interface CatalogSignal {
  readonly providerId: string;
  readonly id: string;
  readonly reportId: string;
  readonly displayName: string;
  readonly unit?: string;
}

interface Catalog {
  readonly sources: readonly { readonly providerId: string; readonly displayName: string }[];
  readonly entities: readonly { readonly providerId: string; readonly id: string; readonly displayName: string }[];
  readonly signals: readonly CatalogSignal[];
}

let gateway: OwnedProcess | undefined;
let app: OwnedProcess | undefined;

test.beforeAll(async () => {
  test.setTimeout(240_000);
  gateway = await startGateway();
  app = await startAppServer(gateway.url);
});

test.afterAll(async () => {
  await app?.stop();
  await gateway?.stop();
});

async function pick(page: Page, testId: string, option: string): Promise<void> {
  await page.getByTestId(testId).click();
  const item = page.getByRole('option', { name: option, exact: true });
  await expect(item).toBeVisible();
  await item.click();
  await expect(page.getByRole('listbox')).toBeHidden();
}

test('discovers a numeric stream, shows live values and makes a gateway stop visible', async ({ page }) => {
  if (!gateway || !app) {
    throw new Error('setup failed');
  }

  // The descriptor as the gateway publishes it.
  const response = await fetch(`${gateway.url}/api/v1/catalog`);
  expect(response.status).toBe(200);
  const catalog = (await response.json()) as Catalog;
  const level = catalog.signals.find((s) => s.id === LEVEL_SIGNAL_ID);
  expect(level, 'catalog contains the level signal').toBeDefined();
  if (!level) {
    return;
  }
  expect(level.unit).toBeTruthy();
  const label = `${level.displayName} (${level.unit ?? ''})`;
  const entity = catalog.entities.find((e) => e.providerId === level.providerId);
  const source = catalog.sources.find((s) => s.providerId === level.providerId);
  expect(entity).toBeDefined();
  expect(source).toBeDefined();
  if (!entity || !source) {
    return;
  }

  await page.goto(app.url);
  await expect(page.getByTestId('connection-state')).toHaveText('connected', { timeout: 30_000 });

  await test.step('(a) the numeric stream is discoverable by its descriptor', async () => {
    await pick(page, 'source-select', source.displayName);
    await pick(page, 'entity-select', entity.displayName);
    await page.getByTestId('signal-select').click();
    await expect(page.getByRole('option', { name: label, exact: true })).toBeVisible();
    await page.getByRole('option', { name: label, exact: true }).click();
    await expect(page.getByTestId('signal-select')).toContainText(label);
  });

  await test.step('(b) live values update for the selected stream', async () => {
    await expect(page.getByTestId('provider-id')).toHaveText(level.providerId);
    await expect(page.getByTestId('entity-id')).toHaveText(entity.id);
    await expect(page.getByTestId('signal-id')).toHaveText(level.id);
    await expect(page.getByTestId('value')).toContainText(level.unit ?? '');
    await expect(page.getByTestId('stream-status')).toHaveText('live');

    const seen = new Set<string>();
    await expect
      .poll(
        async () => {
          const received = await page.getByTestId('received-timestamp').textContent();
          const sequence = await page.getByTestId('ingestion-sequence').textContent();
          seen.add(`${received ?? ''}#${sequence ?? ''}`);
          return seen.size;
        },
        { timeout: 15_000, intervals: [200] },
      )
      .toBeGreaterThanOrEqual(2);
    await expect(page.getByTestId('received-timestamp')).toHaveText(/^\d{4}-\d{2}-\d{2}T/);
  });

  await test.step('(c) killing the gateway is visible within 15 s', async () => {
    await gateway?.stop();
    await expect(page.getByTestId('connection-state')).toHaveText(/interrupted|disconnected/, { timeout: 15_000 });
  });
});
