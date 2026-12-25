// Workflow 2: compare sources over a historical interval, zoom to raw, inspect the original report, export with coverage.
import { readFile } from 'node:fs/promises';
import { B, COMPARABLE, pick, pickStreams } from '../support/demo';
import { expectConnected } from '../support/stack';
import { evidence, expect, test } from '../support/workflow';
import { unzip } from '../support/zip';

test('W2 compares two sources over an interval, zooms to raw, opens a report and exports with coverage', async ({
  page,
  launch,
}) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const stack = await launch();
  const [a, b] = COMPARABLE;
  await page.goto(`${stack.app.url}/#/history`);
  await expectConnected(page);
  await expect(page.getByTestId('history-idle')).toBeVisible();
  // Both sources record for a while; longer for a picture worth looking at.
  await page.waitForTimeout(20_000);

  await test.step('buckets of both sources over one interval, on one scale', async () => {
    await pickStreams(page, [a.label, b.label]);
    await page.getByTestId('history-last-1').click();
    await pick(page, 'history-mode', 'Numeric buckets');
    await page.getByTestId('history-run').click();
    const charts = page.getByTestId('history-chart');
    await expect(charts).toHaveCount(2);
    await expect(charts.first()).toContainText(a.label);
    await expect(charts.last()).toContainText(b.label);
    await expect(page.getByTestId('history-coverage')).toContainText('Retained');
  });

  await test.step('zoom to raw', async () => {
    const buckets = page.getByTestId('history-chart').first().getByTestId('history-bucket');
    const filled = await buckets.evaluateAll((all) =>
      all.flatMap((bucket, i) => (bucket.getAttribute('data-empty') === 'false' ? [i] : [])),
    );
    expect(filled.length).toBeGreaterThan(2);
    await buckets.nth(filled.at(-3) ?? 0).click();
    await buckets.nth(filled.at(-1) ?? 0).click({ modifiers: ['Shift'] });
    await expect(page.getByTestId('history-selected-range')).toContainText('Selected');
    await evidence(page, 'w2-history-buckets');
    await page.getByTestId('history-zoom').click();
    for (const { label } of [a, b]) {
      await expect(page.getByTestId('history-row-stream').filter({ hasText: label }).first()).toBeVisible();
    }
  });

  await test.step('the original report of an observation', async () => {
    const row = page.getByTestId('history-row').filter({ hasText: b.label }).first();
    const received = await row.getByTestId('history-row-received-time').textContent();
    await row.getByTestId('history-open-parent').click();
    const report = page.getByTestId('history-parent');
    await expect(report.getByTestId('history-parent-provider')).toHaveText(B);
    await expect(report.getByTestId('history-parent-received')).toHaveText(received ?? '');
    await expect(report.getByTestId('history-parent-schema')).toContainText('version');
    // The keyboard follows the report that was opened.
    await expect(report.getByRole('heading', { name: 'Original report' })).toBeFocused();
    await evidence(page, 'w2-history-raw-report');
  });

  await test.step('export with coverage', async () => {
    const downloading = page.waitForEvent('download');
    await page.getByTestId('history-export').click();
    const entries = unzip(await readFile(await (await downloading).path()));
    const manifest = JSON.parse(String(entries.get('manifest.json'))) as {
      complete: boolean;
      metadata: { receiptCoverage: { status: string } };
    };
    expect(manifest.complete).toBe(true);
    expect(manifest.metadata.receiptCoverage.status).toBeTruthy();
    expect(entries.get('signals.ndjson')?.length).toBeGreaterThan(0);
    await expect(page.getByTestId('history-export-status')).toContainText('Saved');
  });
});
