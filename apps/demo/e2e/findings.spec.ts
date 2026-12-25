// Regressions of the M8 UI gate review (T-108) that only show in a real browser.
import {
  A,
  B,
  COMPARABLE,
  openWorkspace,
  pick,
  pickStreams,
  runScenario,
  selectComparable,
  sourceCard,
  streamRow,
} from './support/demo';
import { expect, expectConnected, test } from './support/stack';

test('the timeline knows of an interruption that happened on Live', async ({ page, launch }) => {
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/live`);
  await expectConnected(page);
  await selectComparable(page);

  stack.proxy.cut();
  await expect(page.getByTestId('degraded-banner')).toContainText('Connection', { timeout: 30_000 });
  stack.proxy.restore();
  await expectConnected(page);
  for (const { providerId, signalId } of COMPARABLE) {
    await expect(streamRow(page, providerId, signalId).getByTestId('stream-status')).toHaveText('live', {
      timeout: 60_000,
    });
  }

  // Sources is opened only now.
  await openWorkspace(page, 'Sources');
  const entries = (kind: string) => page.locator(`[data-testid="timeline-entry"][data-kind="${kind}"]`);
  await expect(entries('disconnect')).not.toHaveCount(0);
  await expect(entries('reconnect')).not.toHaveCount(0);
  await expect(entries('revalidation')).toHaveCount(3);
  await expect(entries('backfill')).toHaveCount(3);
  await expect(page.getByTestId('timeline-coverage')).toContainText('Recorded since');
});

test('the values of a live chart can be read with the keyboard', async ({ page, launch }) => {
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/live`);
  await expectConnected(page);
  await selectComparable(page);
  const chart = page.getByTestId('unit-chart');
  const plot = chart.getByRole('slider');
  await expect(chart.getByTestId('chart-readout')).toHaveText('Current values');
  await plot.focus();
  await page.keyboard.press('ArrowLeft');
  await expect(chart.getByTestId('chart-readout')).toHaveText(/^Values at \d{2}:\d{2}:\d{2}$/);
  await expect(plot).toHaveAttribute('aria-valuetext', /^Values at .*Sample level.*: \d+/);
  await page.keyboard.press('Escape');
  await expect(chart.getByTestId('chart-readout')).toHaveText('Current values');
});

test('sources tells its requests apart', async ({ page, launch }) => {
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/sources`);
  await expectConnected(page);
  const card = sourceCard(page, B);
  await runScenario(card, 'interrupted');
  await runScenario(card, 'normal');
  const identities = card.getByTestId('request-identity');
  await expect(identities.nth(0)).toContainText('scenario: normal');
  await expect(identities.nth(1)).toContainText('scenario: interrupted');
  expect(await identities.nth(0).textContent()).not.toBe(await identities.nth(1).textContent());
});

test('history ranges shrink, rows have distinct names and closing a report returns the focus', async ({
  page,
  launch,
}) => {
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/history`);
  await expectConnected(page);
  await page.waitForTimeout(4_000);
  await pickStreams(page, [COMPARABLE[0].label]);
  await page.getByTestId('history-last-1').click();

  await test.step('a range grows and shrinks from its anchor', async () => {
    await pick(page, 'history-mode', 'Numeric buckets');
    await page.getByTestId('history-run').click();
    const buckets = page.getByTestId('history-chart').first().getByTestId('history-bucket');
    const pressed = page.getByTestId('history-chart').first().locator('[aria-pressed="true"]');
    await buckets.nth(10).click();
    await buckets.nth(20).click({ modifiers: ['Shift'] });
    await expect(pressed).toHaveCount(11);
    // Soft, so that one run reports each of the three behaviours this test covers.
    await buckets.nth(15).click({ modifiers: ['Shift'] });
    await expect.soft(pressed).toHaveCount(6);
    await buckets.nth(15).focus();
    await page.keyboard.press('Shift+ArrowLeft');
    await expect.soft(pressed).toHaveCount(5);
    // Across the anchor the range turns round.
    await buckets.nth(8).click({ modifiers: ['Shift'] });
    await expect.soft(pressed).toHaveCount(3);
  });

  await test.step('each row names what it opens', async () => {
    await pick(page, 'history-mode', 'Raw observations');
    await page.getByTestId('history-run').click();
    const open = page.getByTestId('history-open-parent');
    await expect
      .soft(open.first())
      .toHaveAccessibleName(/^Open the original report of .*Sample level.*\d{2}:\d{2}:\d{2}/);
    expect.soft(await open.nth(0).getAttribute('aria-label')).not.toBe(await open.nth(1).getAttribute('aria-label'));
  });

  await test.step('closing the report returns to the row', async () => {
    const row = page.getByTestId('history-open-parent').nth(2);
    await row.focus();
    await page.keyboard.press('Enter');
    await expect(page.getByTestId('history-parent-provider')).toHaveText(A);
    const close = page.getByRole('button', { name: 'Close the original report' });
    await close.focus();
    await page.keyboard.press('Enter');
    await expect(row).toBeFocused();
  });
});
