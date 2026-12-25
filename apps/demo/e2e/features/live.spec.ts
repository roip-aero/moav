import { readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import type { Page } from '@playwright/test';
import { repoRoot } from '../support/processes';
import { expect, test } from '../support/stack';
import type { Stack } from '../support/stack';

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

/** The level stream as the running gateway publishes it. */
async function findTarget(stack: Stack): Promise<Target> {
  const response = await fetch(`${stack.gateway.url}/api/v1/catalog`);
  expect(response.status).toBe(200);
  const catalog = (await response.json()) as Catalog;
  const signal = catalog.signals.find((s) => s.id === LEVEL_SIGNAL_ID);
  const entity = catalog.entities.find((e) => e.providerId === signal?.providerId);
  const source = catalog.sources.find((s) => s.providerId === signal?.providerId);
  if (!signal?.unit || !entity || !source) {
    throw new Error('The catalog lacks the level signal with a unit, its entity or its source.');
  }
  return { source: source.displayName, entity, signal };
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

test('discovers the published descriptor and shows live values', async ({ page, launch }) => {
  const stack = await launch({ providerType: 'SyntheticUavA' });
  const t = await findTarget(stack);
  await selectStream(page, stack.app.url, t, labelOf(t.signal));
  await expectLiveValues(page, t, t.signal.unit ?? '');
});

test('discovers a changed descriptor, keeps the live stream and makes a gateway stop visible', async ({
  page,
  launch,
}) => {
  const stack = await launch({
    providerType: 'SyntheticUavA',
    prepare: async (directory) => {
      const fixture = await readFile(path.join(repoRoot, 'contracts/fixtures/a-overview/catalog.json'), 'utf8');
      const catalog = JSON.parse(fixture) as Catalog;
      const signals = catalog.signals.map((signal) =>
        signal.id === LEVEL_SIGNAL_ID ? { ...signal, displayName: 'Revised level', unit: 'ticks' } : signal,
      );
      const catalogPath = path.join(directory, 'catalog.json');
      await writeFile(catalogPath, JSON.stringify({ ...catalog, revision: 'demo-a-r2', signals }));
      return { catalogPath };
    },
  });
  const t = await findTarget(stack);
  expect(t.signal).toMatchObject({ displayName: 'Revised level', unit: 'ticks' });

  await test.step('the picker shows the changed display name and unit', async () => {
    await selectStream(page, stack.app.url, t, labelOf(t.signal));
  });

  await test.step('live values from the real gateway keep updating with the changed unit', async () => {
    await expectLiveValues(page, t, 'ticks');
  });

  await test.step('killing the gateway shows a visible interrupted or disconnected state within 15 s', async () => {
    await stack.gateway.stop();
    const down = page.getByTestId('connection-state').filter({ hasText: /^\s*(interrupted|disconnected)\s*$/ });
    await expect(down).toBeVisible({ timeout: 15_000 });
  });
});
