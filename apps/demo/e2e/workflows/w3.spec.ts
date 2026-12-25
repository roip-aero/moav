// Workflow 3: inject repeated, invalid and late observations; compare eligibility, raw history, quality, diagnostics.
import type { Page } from '@playwright/test';
import {
  A,
  B,
  COMPARABLE,
  countOf,
  expectAdvance,
  openWorkspace,
  pick,
  pickStreams,
  runScenario,
  signalBox,
  sourceCard,
  streamRow,
} from '../support/demo';
import { expectConnected } from '../support/stack';
import { evidence, expect, test } from '../support/workflow';

async function query(page: Page, choices: Readonly<Record<string, string>>): Promise<void> {
  for (const [testId, option] of Object.entries(choices)) await pick(page, testId, option);
  await page.getByTestId('history-run').click();
  await expect(page.getByTestId('history-row').first()).toBeVisible();
}

test('W3 shows repeated, invalid and late observations apart from the eligible ones', async ({ page, launch }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const stack = await launch();
  const [level] = COMPARABLE;
  await page.goto(`${stack.app.url}/#/sources`);
  await expectConnected(page);
  const a = sourceCard(page, A);
  const b = sourceCard(page, B);

  await test.step('inject invalid, repeated, late and malformed observations into one source', async () => {
    await runScenario(a, 'out-of-range');
    await page.waitForTimeout(1_500);
    for (const [scenario, counter] of [
      ['duplicate', 'duplicate'],
      ['late', 'delayed'],
      ['malformed', 'malformed'],
    ] as const) {
      await runScenario(a, scenario);
      await expect.poll(() => countOf(a, counter), { timeout: 30_000 }).toBeGreaterThan(1);
    }
  });

  await test.step('diagnostics count each kind, at its source only', async () => {
    const gateway = page.getByTestId('gateway-counts');
    for (const counter of ['duplicates', 'outOfOrder', 'rejected']) {
      await expect.poll(() => countOf(gateway, counter), { timeout: 30_000 }).toBeGreaterThan(0);
    }
    for (const counter of ['duplicate', 'delayed', 'malformed']) {
      expect(await countOf(b, counter), counter).toBe(0);
    }
    await expect(b.getByTestId('source-state')).toHaveText('Active');
    await evidence(page, 'w3-sources-diagnostics');
  });

  await test.step('only eligible observations become the current value', async () => {
    await runScenario(a, 'duplicate');
    await openWorkspace(page, 'Live');
    await signalBox(page, level.providerId, level.signalId).check();
    const row = streamRow(page, level.providerId, level.signalId);
    await expect(row.getByTestId('stream-status')).toHaveText('live');
    await expectAdvance(row.getByTestId('received-timestamp'));
    await expect(row).not.toContainText('duplicate');
    await openWorkspace(page, 'Sources');
    await runScenario(a, 'normal');
  });

  await test.step('raw history keeps them all, with their quality', async () => {
    await openWorkspace(page, 'History');
    await pickStreams(page, [level.label]);
    await page.getByTestId('history-last-5').click();
    const rows = page.getByTestId('history-row');
    const flagged = (label: string) => rows.filter({ has: page.locator('.v-chip', { hasText: label }) });

    await query(page, { 'history-mode': 'Raw observations' });
    await expect(flagged('Outside expected range').first()).toBeVisible();
    // Show the table from the first repeated observation on.
    await flagged('Duplicate')
      .first()
      .evaluate((row: HTMLElement) => {
        const area = row.closest('.scroll-area');
        const head = row.closest('table')?.tHead;
        if (area && head) area.scrollTop = row.offsetTop - head.offsetHeight;
      });
    await evidence(page, 'w3-history-quality');

    await query(page, { 'history-flag-duplicate': 'Only' });
    await expect(flagged('Duplicate')).toHaveCount(await rows.count());
    await query(page, { 'history-flag-duplicate': 'Hide' });
    await expect(flagged('Duplicate')).toHaveCount(0);
    await query(page, { 'history-flag-duplicate': 'Show', 'history-flag-outOfOrder': 'Only' });
    await expect(flagged('Late')).toHaveCount(await rows.count());
    await query(page, { 'history-flag-outOfOrder': 'Show', 'history-quality': 'Valid measurements only' });
    for (const label of ['Duplicate', 'Late', 'Invalid']) await expect(flagged(label), label).toHaveCount(0);
  });
});
