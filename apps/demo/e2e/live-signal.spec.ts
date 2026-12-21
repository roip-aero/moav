import { expect, test } from '@playwright/test';
import type { Page } from '@playwright/test';
import { startGateway, startAppServer } from './processes';
import type { OwnedProcess } from './processes';

// The tests may use fixture knowledge to decide what to look for; the application itself discovers everything.
const LEVEL_SIGNAL_ID = 'a.level';

interface CatalogSignal {
  readonly providerId: string;
  readonly id: string;
  readonly displayName: string;
  readonly unit?: string;
}

interface Catalog {
  readonly sources: readonly { readonly providerId: string; readonly displayName: string }[];
  readonly entities: readonly { readonly providerId: string; readonly id: string; readonly displayName: string }[];
  readonly signals: readonly CatalogSignal[];
}

interface Target {
  readonly source: string;
  readonly entity: { readonly id: string; readonly displayName: string };
  readonly signal: CatalogSignal;
}

let gateway: OwnedProcess | undefined;
let app: OwnedProcess | undefined;
let target: Target | undefined;

test.describe.configure({ mode: 'serial' });

test.beforeAll(async () => {
  test.setTimeout(240_000);
  gateway = await startGateway();
  app = await startAppServer(gateway.url);

  // The descriptor as the real gateway publishes it.
  const response = await fetch(`${gateway.url}/api/v1/catalog`);
  expect(response.status).toBe(200);
  const catalog = (await response.json()) as Catalog;
  const signal = catalog.signals.find((s) => s.id === LEVEL_SIGNAL_ID);
  const entity = catalog.entities.find((e) => e.providerId === signal?.providerId);
  const source = catalog.sources.find((s) => s.providerId === signal?.providerId);
  if (!signal?.unit || !entity || !source) {
    throw new Error('The catalog lacks the level signal with a unit, its entity or its source.');
  }
  target = { source: source.displayName, entity, signal };
});

test.afterAll(async () => {
  await app?.stop();
  await gateway?.stop();
});

function setup(): { gateway: OwnedProcess; app: OwnedProcess; target: Target } {
  if (!gateway || !app || !target) {
    throw new Error('setup failed');
  }
  return { gateway, app, target };
}

function labelOf(signal: CatalogSignal): string {
  return `${signal.displayName} (${signal.unit ?? ''})`;
}

async function pick(page: Page, testId: string, option: string): Promise<void> {
  await page.getByTestId(testId).click();
  const item = page.getByRole('option', { name: option, exact: true });
  await expect(item).toBeVisible();
  await item.click();
  await expect(page.getByRole('listbox')).toBeHidden();
}

/** Opens the app, waits for the connection and selects the target stream by the label the picker must show. */
async function selectStream(page: Page, url: string, t: Target, label: string): Promise<void> {
  await page.goto(url);
  await expect(page.getByTestId('connection-state').filter({ hasText: /^\s*connected\s*$/ })).toBeVisible({
    timeout: 30_000,
  });
  await pick(page, 'source-select', t.source);
  await pick(page, 'entity-select', t.entity.displayName);
  await page.getByTestId('signal-select').click();
  await expect(page.getByRole('option', { name: label, exact: true })).toBeVisible();
  await page.getByRole('option', { name: label, exact: true }).click();
  await expect(page.getByTestId('signal-select')).toContainText(label);
}

/**
 * Samples the live row until at least two distinct finite numeric values and two distinct deliveries have been shown.
 * Every sample must belong to the selected stream and carry `unit`.
 */
async function expectLiveValues(page: Page, t: Target, unit: string): Promise<void> {
  await expect(page.getByTestId('stream-status')).toHaveText('live');
  const unitSuffix = ` ${unit}`;
  const deliveries = new Set<string>();
  const values = new Set<number>();
  await expect
    .poll(
      async () => {
        const text = async (id: string): Promise<string> => (await page.getByTestId(id).textContent()) ?? '';
        const [provider, entityId, signalId, value, received, sequence] = await Promise.all([
          text('provider-id'),
          text('entity-id'),
          text('signal-id'),
          text('value'),
          text('received-timestamp'),
          text('ingestion-sequence'),
        ]);
        expect([provider, entityId, signalId]).toEqual([t.signal.providerId, t.entity.id, t.signal.id]);
        expect(value.endsWith(unitSuffix), `value '${value}' ends with '${unitSuffix}'`).toBe(true);
        const numeric = Number(value.slice(0, -unitSuffix.length));
        expect(Number.isFinite(numeric), `value '${value}' is a finite number`).toBe(true);
        values.add(numeric);
        deliveries.add(`${received}#${sequence}`);
        return Math.min(values.size, deliveries.size);
      },
      { timeout: 20_000, intervals: [200] },
    )
    .toBeGreaterThanOrEqual(2);
  await expect(page.getByTestId('received-timestamp')).toHaveText(/^\d{4}-\d{2}-\d{2}T/);
}

test('discovers the published descriptor and shows live values', async ({ page }) => {
  const { app: server, target: t } = setup();
  await selectStream(page, server.url, t, labelOf(t.signal));
  await expectLiveValues(page, t, t.signal.unit ?? '');
});

test('discovers a changed descriptor, keeps the live stream and makes a gateway stop visible', async ({ page }) => {
  const { app: server, gateway: gw, target: t } = setup();
  const changed: CatalogSignal = {
    ...t.signal,
    displayName: `${t.signal.displayName} (revised)`,
    unit: `e2e-${t.signal.unit ?? ''}`,
  };

  // Only the catalog response is changed: the real gateway answers it, and live data still comes from its hub.
  let rewritten = 0;
  await page.route(/\/api\/v1\/catalog(?:\?.*)?$/, async (route) => {
    const response = await route.fetch();
    if (response.status() !== 200) {
      await route.fulfill({ response });
      return;
    }
    const body = (await response.json()) as Catalog;
    const signals = body.signals.map((s) =>
      s.providerId === t.signal.providerId && s.id === t.signal.id
        ? { ...s, displayName: changed.displayName, unit: changed.unit }
        : s,
    );
    rewritten++;
    await route.fulfill({ response, json: { ...body, signals } });
  });

  await test.step('the picker shows the changed display name and unit', async () => {
    await selectStream(page, server.url, t, labelOf(changed));
    expect(rewritten).toBeGreaterThan(0);
  });

  await test.step('live values from the real gateway keep updating with the changed unit', async () => {
    await expectLiveValues(page, t, changed.unit ?? '');
  });

  await test.step('killing the gateway shows a visible interrupted or disconnected state within 15 s', async () => {
    await gw.stop();
    const down = page.getByTestId('connection-state').filter({ hasText: /^\s*(interrupted|disconnected)\s*$/ });
    await expect(down).toBeVisible({ timeout: 15_000 });
  });
});
