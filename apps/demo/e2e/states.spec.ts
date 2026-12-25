// Every workspace has its own empty, loading, error and degraded state, each with a way on. The Live workspace's
// loading and error states are in features/live.spec.ts, its degraded state is in workflows/w5.spec.ts.
import type { Page } from '@playwright/test';
import { B, COMPARABLE, openWorkspace, pickStreams, runScenario, sourceCard } from './support/demo';
import { expect, expectConnected, test } from './support/stack';

/** Holds the matching requests until the returned function is called, then lets them through. */
async function hold(page: Page, url: RegExp): Promise<() => Promise<void>> {
  let release: () => void = () => undefined;
  const held = new Promise<void>((resolve) => (release = resolve));
  await page.route(url, async (route) => {
    await held;
    await route.continue().catch(() => undefined);
  });
  return async () => {
    release();
    await page.unroute(url);
  };
}

const CATALOG = /\/api\/v1\/catalog/;
const OPERATIONS = /\/api\/v1\/operations/;
const HISTORY = /\/api\/v1\/history\/signals/;

test('Live, Operations and Sources say when a catalog has nothing for them', async ({ page, launch }) => {
  const stack = await launch();
  await page.route(CATALOG, async (route) => {
    const response = await route.fetch();
    const catalog = (await response.json()) as Record<string, unknown>;
    const nothing = Object.fromEntries(Object.entries(catalog).map(([k, v]) => [k, Array.isArray(v) ? [] : v]));
    await route.fulfill({ response, json: nothing });
  });
  await page.route(OPERATIONS, async (route) => {
    const response = await route.fetch();
    const body = (await response.json()) as object;
    await route.fulfill({ response, json: { ...body, items: [] } });
  });
  await page.goto(`${stack.app.url}/#/live`);
  await expect(page.getByTestId('catalog-empty')).toContainText('Configure a provider');
  await expect(page.getByTestId('no-stream')).toBeVisible();
  await openWorkspace(page, 'Sources');
  await expect(page.getByTestId('sources-empty')).toContainText('Configure a provider');
  await openWorkspace(page, 'Operations');
  await expect(page.getByTestId('operations-empty').getByRole('button', { name: 'Read again' })).toBeVisible();
});

test('History has empty, loading, error and degraded states', async ({ page, launch }) => {
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/history`);
  await expectConnected(page);
  await expect(page.getByTestId('history-idle')).toContainText('Pick streams');
  await expect(page.getByTestId('history-problem')).toBeVisible();
  await pickStreams(page, [COMPARABLE[0].label]);

  await test.step('nothing found', async () => {
    await page.getByTestId('history-from').locator('input').fill('2020-01-01T00:00:00Z');
    await page.getByTestId('history-to').locator('input').fill('2020-01-01T00:01:00Z');
    await page.getByTestId('history-run').click();
    await expect(page.getByTestId('history-empty')).toContainText('Widen the interval');
    // What is not recorded is said, not hidden.
    await expect(page.locator('[data-testid^="history-warning-"]').first()).toBeVisible();
  });

  await test.step('loading', async () => {
    const release = await hold(page, HISTORY);
    await page.getByTestId('history-last-1').click();
    await page.getByTestId('history-run').click();
    await expect(page.getByTestId('history-loading')).toBeVisible();
    await release();
    await expect(page.getByTestId('history-row').first()).toBeVisible();
  });

  await test.step('a failed query can be run again', async () => {
    await page.route(HISTORY, (route) => route.fulfill({ status: 500 }));
    await page.getByTestId('history-run').click();
    const failure = page.locator('[data-testid^="history-failure-"]');
    await expect(failure).toBeVisible();
    await page.unroute(HISTORY);
    await failure.getByRole('button').click();
    await expect(page.getByTestId('history-row').first()).toBeVisible();
  });
});

test('History says that the gateway does not record', async ({ page, launch }) => {
  const stack = await launch({ env: { History__Enabled: 'false' } });
  await page.goto(`${stack.app.url}/#/history`);
  await expectConnected(page);
  const failure = page.getByTestId('history-failure-disabled');
  await expect(failure).toBeVisible();
  await expect(failure.getByRole('button')).toBeVisible();
});

test('Operations and Sources have empty, loading, error and degraded states', async ({ page, launch }) => {
  const stack = await launch();

  await test.step('loading and failed operations', async () => {
    const release = await hold(page, OPERATIONS);
    await page.goto(`${stack.app.url}/#/operations`);
    await expect(page.getByTestId('operations-loading')).toBeVisible();
    await expect(page.getByTestId('no-operation')).toContainText('Pick an operation');
    await expect(page.getByTestId('no-requests')).toBeVisible();
    await release();
    await expect(page.getByTestId('operation-source')).toHaveCount(3);

    await page.route(OPERATIONS, (route) => route.fulfill({ status: 404 }));
    await page.reload();
    const error = page.getByTestId('operations-error');
    await expect(error).toContainText('Operations unavailable');
    // Connecting reads the list once more by itself; what is tested here is the button.
    await expectConnected(page);
    await page.waitForLoadState('networkidle');
    await page.unroute(OPERATIONS);
    await error.getByRole('button', { name: 'Retry' }).click();
    await expect(page.getByTestId('operation-source')).toHaveCount(3);
  });

  await test.step('loading and failed catalog', async () => {
    const release = await hold(page, CATALOG);
    await page.goto(`${stack.app.url}/#/sources`);
    await page.reload();
    await expect(page.getByTestId('catalog-loading')).toBeVisible();
    await release();
    await expect(page.getByTestId('source-card')).toHaveCount(3);
    await expect(page.getByTestId('timeline-empty')).toBeVisible();

    await page.route(CATALOG, (route) => route.fulfill({ status: 404 }));
    await page.reload();
    const error = page.getByTestId('catalog-error');
    await expect(error).toContainText('Catalog unavailable');
    await expectConnected(page);
    await page.waitForLoadState('networkidle');
    await page.unroute(CATALOG);
    await error.getByRole('button', { name: 'Retry' }).click();
    await expect(page.getByTestId('source-card')).toHaveCount(3);
  });

  await test.step('degraded: the affected source is named, and a refused request says why', async () => {
    await runScenario(sourceCard(page, B), 'interrupted');
    await expect(page.getByTestId('degraded-banner')).toContainText('Synthetic UAV B');
    await openWorkspace(page, 'Operations');
    await expect(page.getByTestId('degraded-banner')).toContainText('Synthetic UAV B (interrupted)');
    await page.locator('[data-testid="operation"][data-operation="b.sim.pause"]').click();
    await page.getByTestId('submit').click();
    await expect(page.getByTestId('submission')).toContainText('did not accept');
  });
});
