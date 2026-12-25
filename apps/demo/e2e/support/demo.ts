// What the specs know about the combined demo adapter. The application itself discovers all of it.
import type { Locator, Page } from '@playwright/test';
import { expect } from './stack';

export const A = 'demo.uav-a';
export const B = 'demo.uav-b';
export const STATION = 'demo.station';

export const SOURCE_NAMES: Readonly<Record<string, string>> = {
  [A]: 'Synthetic UAV A',
  [B]: 'Synthetic UAV B',
  [STATION]: 'Synthetic ground station',
};

/** The comparable numeric signal of each source, and the name history gives the stream. */
export const COMPARABLE = [
  { providerId: A, signalId: 'a.level', label: 'Synthetic UAV A · Unit A · Sample level (count)' },
  { providerId: B, signalId: 'b.review-score', label: 'Synthetic UAV B · Unit B · Review score (count)' },
  { providerId: STATION, signalId: 'station.depth', label: 'Synthetic ground station · Desk 1 · Queue depth (count)' },
] as const;

export type WorkspaceName = 'Live' | 'History' | 'Operations' | 'Sources';
export const WORKSPACES: readonly WorkspaceName[] = ['Live', 'History', 'Operations', 'Sources'];

/** Follows the navigation, through its drawer on a narrow page. */
export async function openWorkspace(page: Page, name: WorkspaceName): Promise<void> {
  const toggle = page.getByTestId('nav-toggle');
  if (await toggle.isVisible()) await toggle.click();
  await page.getByRole('navigation', { name: 'Workspaces' }).getByRole('link', { name }).click();
  await expect(page.getByRole('heading', { level: 1 })).toHaveText(name);
}

// ---- Live ---------------------------------------------------------------------------------------------------------------

export function signalBox(page: Page, providerId: string, signalId: string): Locator {
  return page.locator(`input[data-provider="${providerId}"][data-signal="${signalId}"]`).first();
}

export function streamRow(page: Page, providerId: string, signalId: string): Locator {
  return page.locator(`[data-testid="stream-row"][data-provider="${providerId}"][data-signal="${signalId}"]`);
}

/** Selects the comparable signal of each source and waits until all of them are live. */
export async function selectComparable(page: Page): Promise<void> {
  for (const { providerId, signalId } of COMPARABLE) {
    await signalBox(page, providerId, signalId).check();
  }
  for (const { providerId, signalId } of COMPARABLE) {
    await expect(streamRow(page, providerId, signalId).getByTestId('stream-status')).toHaveText('live');
  }
}

/** Waits until the element has shown two different texts. */
export async function expectAdvance(element: Locator): Promise<void> {
  await expect(element).not.toHaveText('');
  const first = (await element.textContent()) ?? '';
  await expect(element).not.toHaveText(first, { timeout: 30_000 });
}

// ---- History ------------------------------------------------------------------------------------------------------------

export async function pick(page: Page, testId: string, option: string): Promise<void> {
  await page.getByTestId(testId).click();
  await page.getByRole('option', { name: option, exact: true }).click();
  // The list fades out; the next one must not be mistaken for it.
  await expect(page.getByRole('option')).toHaveCount(0);
}

export async function pickStreams(page: Page, labels: readonly string[]): Promise<void> {
  await page.getByTestId('history-streams').click();
  for (const label of labels) {
    await page.getByRole('option', { name: label, exact: true }).click();
  }
  await page.keyboard.press('Escape');
}

// ---- Operations ---------------------------------------------------------------------------------------------------------

export async function chooseOperation(page: Page, operationId: string): Promise<void> {
  await page.locator(`[data-testid="operation"][data-operation="${operationId}"]`).click();
  await expect(page.getByTestId('submit-form')).toContainText(operationId);
  await expect(inputEditor(page)).toBeVisible();
}

export function inputEditor(page: Page): Locator {
  return page.getByTestId('input-editor').locator('textarea').first();
}

/** Submits and returns the detail view of the accepted request. */
export async function submitRequest(page: Page): Promise<Locator> {
  await page.getByTestId('submit').click();
  const id = (await page.getByTestId('accepted-id').textContent()) ?? '';
  expect(id).not.toBe('');
  const detail = page.getByTestId('request-detail');
  await expect(detail).toHaveAttribute('data-request', id);
  return detail;
}

/** Waits for the lifecycle status of a request's detail view. */
export async function expectStatus(detail: Locator, status: string): Promise<void> {
  await expect(detail.getByTestId('status')).toHaveAttribute('data-status', status, { timeout: 30_000 });
}

// ---- Sources ------------------------------------------------------------------------------------------------------------

export function sourceCard(page: Page, providerId: string): Locator {
  return page.locator(`[data-testid="source-card"][data-provider="${providerId}"]`);
}

/** Runs one control of a source and waits for the outcome of its request. */
export async function runControl(source: Locator, kind: string): Promise<Locator> {
  await source.locator(`[data-testid="control"][data-kind="${kind}"]`).getByRole('button').click();
  const request = source.getByTestId('request').first();
  await expect(request).toHaveAttribute('data-kind', kind);
  await expect(request.getByTestId('request-status')).toHaveText('succeeded', { timeout: 30_000 });
  return request;
}

export async function runScenario(source: Locator, scenario: string): Promise<void> {
  await source.locator('[data-kind="scenario"] select[data-field="scenario"]').selectOption(scenario);
  const request = await runControl(source, 'scenario');
  await expect(request.getByTestId('request-result')).toContainText(`"scenario": "${scenario}"`);
}

/** The number a counter shows. */
export async function countOf(scope: Locator, name: string): Promise<number> {
  const text = (await scope.locator(`[data-count="${name}"]`).textContent()) ?? '';
  return Number(text.replaceAll(',', ''));
}

/** How far the page can scroll sideways; 0 when it fits. */
export function sidewaysScroll(page: Page): Promise<number> {
  return page.evaluate(() => Math.max(0, document.documentElement.scrollWidth - window.innerWidth));
}
