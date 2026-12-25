// The served demo: layout and landmarks, loading, empty and error states, accessibility and page width.
import AxeBuilder from '@axe-core/playwright';
import type { Page } from '@playwright/test';
import {
  COMPARABLE,
  WORKSPACES,
  expectAdvance,
  openWorkspace,
  sidewaysScroll,
  signalBox,
  streamRow,
} from '../../apps/demo/e2e/support/demo';
import { expectConnected } from '../../apps/demo/e2e/support/stack';
import { expect, test } from './support/stack';

const CATALOG = /\/api\/v1\/catalog/;
const { providerId, signalId } = COMPARABLE[0];
const VIEWPORTS = [
  { width: 375, height: 812 },
  { width: 1440, height: 900 },
] as const;

test.use({ contextOptions: { reducedMotion: 'reduce' } });

async function openLive(page: Page, url: string): Promise<void> {
  await page.goto(`${url}/#/live`);
  await expectConnected(page);
  await expect(page.getByTestId('tree-source')).toHaveCount(3);
}

async function selectStream(page: Page): Promise<void> {
  await signalBox(page, providerId, signalId).check();
  await expect(streamRow(page, providerId, signalId).getByTestId('stream-status')).toHaveText('live');
}

async function expectAccessible(page: Page, what: string): Promise<void> {
  // Colours fade for a moment after a state change; contrast is judged once they have settled.
  await page.waitForTimeout(500);
  const { violations } = await new AxeBuilder({ page }).analyze();
  const serious = violations
    .filter((v) => v.impact === 'serious' || v.impact === 'critical')
    .map((v) => `${v.id}: ${v.nodes.map((n) => `${n.target.join(' ')} ${n.any[0]?.message ?? ''}`).join('; ')}`);
  expect(serious, what).toEqual([]);
}

/** Every control a user can reach has a role (its own or its element's) and an accessible name. */
async function expectNamedControls(page: Page, what: string): Promise<void> {
  const selector = [
    'button',
    'a[href]',
    'input:not([type="hidden"])',
    'select',
    'textarea',
    'summary',
    '[role="button"]',
    '[role="checkbox"]',
    '[role="combobox"]',
    '[role="tab"]',
    '[tabindex]:not([tabindex="-1"])',
  ].join(', ');
  const controls = await page.locator(selector).filter({ visible: true }).all();
  expect(controls.length, what).toBeGreaterThan(0);
  for (const control of controls) {
    const { skipped, roleless, markup } = await control.evaluate((e) => ({
      skipped: e.closest('[aria-hidden="true"], [inert]') !== null || (e as HTMLButtonElement).disabled === true,
      roleless: !e.getAttribute('role') && !e.matches('button, a[href], input, select, textarea, summary'),
      markup: e.outerHTML.slice(0, 160),
    }));
    if (skipped) continue;
    expect(roleless, `${what}: no role on ${markup}`).toBe(false);
    await expect(control, `${what}: no name on ${markup}`).toHaveAccessibleName(/\S/, { timeout: 1_000 });
  }
}

test('shows the catalog and a live value between named landmarks', async ({ page, demo }) => {
  await page.setViewportSize(VIEWPORTS[1]);
  await openLive(page, demo.url);

  await expect(page.getByRole('banner', { name: 'Application' })).toBeVisible();
  await expect(page.getByRole('navigation', { name: 'Workspaces' })).toBeVisible();
  const main = page.getByRole('main', { name: 'Workspace content' });
  await expect(main.getByRole('heading', { level: 1 })).toHaveText('Live');
  await expect(page.getByTestId('catalog-revision')).toBeVisible();

  await selectStream(page);
  const row = streamRow(page, providerId, signalId);
  await expect(row.getByTestId('value')).not.toBeEmpty();
  await expectAdvance(row.getByTestId('received-timestamp'));
});

test('says when it is loading and when there is nothing to show', async ({ page, demo }) => {
  let release: () => void = () => undefined;
  const held = new Promise<void>((resolve) => (release = resolve));
  await page.route(CATALOG, async (route) => {
    await held;
    await route.continue().catch(() => undefined);
  });
  await page.goto(`${demo.url}/#/live`);
  await expect(page.getByTestId('catalog-loading')).toBeVisible();
  await expectAccessible(page, 'loading');
  release();
  await expect(page.getByTestId('tree-source')).toHaveCount(3);
  await expect(page.getByTestId('no-stream')).toContainText('Nothing selected');
  await page.unroute(CATALOG);

  await page.route(CATALOG, async (route) => {
    const response = await route.fetch();
    const catalog = (await response.json()) as Record<string, unknown>;
    const nothing = Object.fromEntries(Object.entries(catalog).map(([k, v]) => [k, Array.isArray(v) ? [] : v]));
    await route.fulfill({ response, json: nothing });
  });
  await page.reload();
  await expect(page.getByTestId('catalog-empty')).toContainText('Configure a provider');
  await expectAccessible(page, 'empty catalog');
});

test('says when the gateway is gone, and recovers', async ({ page, demo }) => {
  await openLive(page, demo.url);
  await selectStream(page);
  const received = streamRow(page, providerId, signalId).getByTestId('received-timestamp');
  const connection = page.getByTestId('connection-state');
  /** After a long outage the SDK stops retrying and offers a button instead. */
  const reconnect = async (): Promise<void> => {
    await expect(async () => {
      const button = page.getByTestId('reconnect');
      if (await button.isVisible()) await button.click();
      await expect(connection).toHaveText('connected', { timeout: 2_000 });
    }).toPass({ timeout: 120_000 });
  };

  await test.step('lost while watching', async () => {
    await demo.stopGateway();
    await expect(page.getByTestId('degraded-banner')).toContainText('Connection');
    await expect(connection).not.toHaveText('connected');
    await expectAccessible(page, 'connection lost');
    await demo.startGateway();
    await reconnect();
    await expectAdvance(received);
    await expect(page.getByTestId('degraded-banner')).toBeHidden();
  });

  await test.step('absent when the page is opened', async () => {
    await demo.stopGateway();
    await page.reload();
    const error = page.getByTestId('catalog-error');
    await expect(error).toContainText('Catalog unavailable');
    await expectAccessible(page, 'catalog unavailable');
    await expectNamedControls(page, 'catalog unavailable');
    await demo.startGateway();
    await error.getByRole('button', { name: 'Retry' }).click();
    await expect(page.getByTestId('tree-source')).toHaveCount(3);
    await reconnect();
    await expect(error).toBeHidden();
  });
});

for (const viewport of VIEWPORTS) {
  const size = `${viewport.width}x${viewport.height}`;

  test(`is accessible and fits the page at ${size}`, async ({ page, demo }) => {
    await page.setViewportSize(viewport);
    await openLive(page, demo.url);
    await selectStream(page);

    for (const workspace of WORKSPACES) {
      await openWorkspace(page, workspace);
      // The drawer of a narrow page has closed again.
      await expect(page.getByTestId('nav-toggle')).toHaveCount(viewport.width < 960 ? 1 : 0);
      await expectAccessible(page, `${workspace} at ${size}`);
      await expectNamedControls(page, `${workspace} at ${size}`);
      expect(await sidewaysScroll(page), `${workspace} scrolls sideways at ${size}`).toBe(0);
    }
  });
}

test('has no serious violations in the dark theme', async ({ page, demo }) => {
  await page.emulateMedia({ colorScheme: 'dark', reducedMotion: 'reduce' });
  await openLive(page, demo.url);
  await expect(page.locator('.v-application')).toHaveClass(/v-theme--dark/);
  await selectStream(page);
  await expectAccessible(page, 'Live, dark');
});
