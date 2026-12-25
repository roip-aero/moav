import type { Locator, Page } from '@playwright/test';
import { expect, expectConnected, test } from '../support/stack';
import type { Stack } from '../support/stack';

// The tests read the running gateway's catalog to decide what to do; the application discovers everything itself.
interface Operation {
  readonly providerId: string;
  readonly id: string;
  readonly capabilities: readonly string[];
  readonly target: { readonly requirement: 'none' | 'optional' | 'required' };
  readonly timeout: { readonly minimumMs: number; readonly maximumMs: number };
  readonly supportsProgress: boolean;
  readonly cancellable: boolean;
}

async function readOperations(stack: Stack): Promise<readonly Operation[]> {
  const response = await fetch(`${stack.gateway.url}/api/v1/operations?limit=500`);
  expect(response.status).toBe(200);
  return ((await response.json()) as { items: readonly Operation[] }).items;
}

function find(operations: readonly Operation[], what: string, match: (o: Operation) => boolean): Operation {
  const found = operations.find(match);
  if (!found) throw new Error(`The catalog has no ${what} operation.`);
  return found;
}

async function choose(page: Page, operation: Operation): Promise<void> {
  await page
    .locator(`[data-testid="operation"][data-provider="${operation.providerId}"][data-operation="${operation.id}"]`)
    .click();
  await expect(page.getByTestId('submit-form')).toContainText(operation.id);
  await expect(editor(page)).toBeVisible();
}

function editor(page: Page): Locator {
  return page.getByTestId('input-editor').locator('textarea').first();
}

/** Submits and returns the detail view of the accepted request. */
async function submit(page: Page): Promise<Locator> {
  await page.getByTestId('submit').click();
  const id = (await page.getByTestId('accepted-id').textContent()) ?? '';
  expect(id).not.toBe('');
  const detail = page.getByTestId('request-detail');
  await expect(detail).toHaveAttribute('data-request', id);
  return detail;
}

const status = (detail: Locator): Locator => detail.getByTestId('status');

test('discovers operations, validates input and shows every terminal result', async ({ page, launch }) => {
  const stack = await launch();
  const operations = await readOperations(stack);
  const steps = find(operations, 'progress', (o) => o.supportsProgress && o.cancellable);
  const invalid = find(
    operations,
    'invalid output',
    (o) => o.id.includes('invalid') && o.capabilities.includes('failure'),
  );

  await page.goto(`${stack.app.url}/#/operations`);
  await expectConnected(page);
  await expect(page.getByTestId('operation')).toHaveCount(operations.length);
  await expect(page.getByTestId('operation-source')).toHaveCount(new Set(operations.map((o) => o.providerId)).size);

  await test.step('an operation that requires a target cannot be submitted without one', async () => {
    await choose(
      page,
      find(operations, 'target requiring', (o) => o.target.requirement === 'required'),
    );
    await expect(page.getByTestId('submit')).toBeDisabled();
    await page.getByTestId('submit-form').locator('.v-select .v-field').click();
    await page.getByRole('option').first().click();
    await expect(page.getByTestId('submit')).toBeEnabled();
  });

  await choose(page, steps);
  await expect(editor(page)).toHaveValue(/"steps"/);

  await test.step('a schema violation is listed by path and blocks submission', async () => {
    await editor(page).fill('{"steps": 999, "stepMs": -1}');
    const violations = page.getByTestId('violations');
    await expect(violations).toContainText('/steps violates maximum');
    await expect(violations).toContainText('/stepMs violates minimum');
    await expect(page.getByTestId('submit')).toBeDisabled();
    await editor(page).fill('{"steps": 4, "stepMs": 500}');
    await expect(violations).toBeHidden();
    await page
      .getByTestId('timeout')
      .locator('input')
      .fill(String(steps.timeout.maximumMs + 1));
    await expect(page.getByTestId('submit')).toBeDisabled();
    await page.getByTestId('timeout').locator('input').fill('');
  });

  await test.step('success with progress, also while another workspace is open', async () => {
    const detail = await submit(page);
    await expect(detail.getByTestId('progress')).toContainText('%');
    await page.goto(`${stack.app.url}/#/live`);
    await page.goto(`${stack.app.url}/#/operations`);
    await expect(status(detail)).toHaveAttribute('data-status', 'succeeded', { timeout: 30_000 });
    await expect(detail.getByTestId('result')).toContainText('"completedSteps": 4');
    await expect(detail.locator('[data-testid="event"][data-status="running"]').first()).toBeVisible();
    await expect(detail.getByTestId('cancel')).toHaveCount(0);
  });

  await test.step('cancellation', async () => {
    await choose(page, steps);
    await editor(page).fill('{"steps": 20, "stepMs": 1000}');
    const detail = await submit(page);
    await expect(status(detail)).toHaveAttribute('data-status', 'running');
    await detail.getByTestId('cancel').click();
    await expect(status(detail)).toHaveAttribute('data-status', 'cancelled', { timeout: 30_000 });
    await expect(status(detail)).toContainText('Cancelled');
  });

  await test.step('timeout', async () => {
    await editor(page).fill('{"steps": 20, "stepMs": 1000}');
    await page.getByTestId('timeout').locator('input').fill(String(steps.timeout.minimumMs));
    const detail = await submit(page);
    await expect(status(detail)).toHaveAttribute('data-status', 'timedOut', { timeout: 30_000 });
    await expect(status(detail)).toContainText('Timed out');
  });

  await test.step('invalid output', async () => {
    await choose(page, invalid);
    const detail = await submit(page);
    await expect(status(detail)).toHaveAttribute('data-status', 'invalidOutput', { timeout: 30_000 });
    await expect(detail.getByTestId('request-error')).toContainText('PROVIDER_OUTPUT_INVALID');
  });

  await test.step('the list holds every request and fits a phone', async () => {
    await expect(page.getByTestId('request-row')).toHaveCount(4);
    await page.setViewportSize({ width: 390, height: 844 });
    expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  });
});
