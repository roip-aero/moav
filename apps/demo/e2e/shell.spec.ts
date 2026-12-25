import { expect, expectConnected, test } from './support/stack';

test('shows connection and health, and remembers the theme override per deployment and adapter', async ({
  page,
  launch,
}) => {
  const stack = await launch();
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.goto(stack.app.url);
  await expectConnected(page);
  await expect(page.getByTestId('health-summary')).toHaveText('healthy · 3/3 sources');
  const app = page.locator('.v-application');
  await expect(app).toHaveClass(/v-theme--dark/);

  await page.getByRole('button', { name: 'Switch to light theme' }).press('Enter');
  await expect(app).toHaveClass(/v-theme--light/);
  const keys = await page.evaluate(() => Object.keys(window.localStorage));
  expect(keys).toContain(`moav-demo:theme:${JSON.stringify([stack.app.url, 'demo.combined'])}`);

  await page.reload();
  await expectConnected(page);
  await expect(app).toHaveClass(/v-theme--light/);
});

test('has a keyboard operable navigation that becomes a drawer below 960 px', async ({ page, launch }) => {
  const stack = await launch();
  await page.setViewportSize({ width: 960, height: 800 });
  await page.goto(stack.app.url);
  const navigation = page.getByRole('navigation', { name: 'Workspaces' });
  const live = navigation.getByRole('link', { name: 'Live' });
  await expect(live).toBeVisible();
  await expect(live).toHaveAttribute('aria-current', 'page');
  await expect(page.getByTestId('nav-toggle')).toHaveCount(0);
  await live.focus();
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/#\/live$/);

  await page.setViewportSize({ width: 959, height: 800 });
  const toggle = page.getByRole('button', { name: 'Workspaces menu' });
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await expect(live).not.toBeInViewport();
  await toggle.press('Enter');
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  await expect(live).toBeInViewport();
  await live.focus();
  await page.keyboard.press('Escape');
  await expect(live).not.toBeInViewport();

  await page.setViewportSize({ width: 390, height: 844 });
  await expectConnected(page);
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
});

test('shows empty, loading, error with retry and degraded states', async ({ page, launch }) => {
  const stack = await launch();
  await test.step('a failing catalog is an error with a working Retry', async () => {
    await page.route('**/api/v1/catalog*', (route) => route.fulfill({ status: 404 }));
    await page.goto(stack.app.url);
    const error = page.getByTestId('catalog-error');
    await expect(error).toContainText('Catalog unavailable');
    await expectConnected(page);
    await page.unroute('**/api/v1/catalog*');
    await error.getByRole('button', { name: 'Retry' }).click();
    await expect(error).toBeHidden();
    await expect(page.getByTestId('catalog-revision')).toBeVisible();
  });

  await test.step('nothing selected is an empty state', async () => {
    await expect(page.getByTestId('no-stream')).toContainText('Pick a source');
  });

  await test.step('a lost connection shows the degraded banner until it is back', async () => {
    await expect(page.getByTestId('degraded-banner')).toBeHidden();
    stack.proxy.cut();
    await expect(page.getByTestId('degraded-banner')).toContainText(/Connection (interrupted|disconnected)/);
    stack.proxy.restore();
    await expectConnected(page);
    await expect(page.getByTestId('degraded-banner')).toBeHidden();
  });
});
