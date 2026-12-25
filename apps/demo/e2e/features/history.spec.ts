import { readFile } from 'node:fs/promises';
import { inflateRawSync } from 'node:zlib';
import type { Page } from '@playwright/test';
import { expect, expectConnected, test } from '../support/stack';

// The test may use fixture knowledge to decide what to look for; the application itself discovers everything.
const COMPARED = ['a.level', 'b.review-score'];

interface Catalog {
  readonly sources: readonly { providerId: string; displayName: string }[];
  readonly entities: readonly { providerId: string; displayName: string }[];
  readonly signals: readonly { providerId: string; id: string; displayName: string; unit?: string }[];
}

interface Stream {
  readonly providerId: string;
  readonly label: string;
}

/** The picker's label of each compared stream. */
async function labels(gatewayUrl: string): Promise<[Stream, Stream]> {
  const catalog = (await (await fetch(`${gatewayUrl}/api/v1/catalog`)).json()) as Catalog;
  const streams = COMPARED.map((id) => {
    const signal = catalog.signals.find((s) => s.id === id);
    const source = catalog.sources.find((s) => s.providerId === signal?.providerId);
    const entity = catalog.entities.find((e) => e.providerId === signal?.providerId);
    if (!signal || !source || !entity) {
      throw new Error(`The catalog lacks ${id}.`);
    }
    const unit = signal.unit ? ` (${signal.unit})` : '';
    return {
      providerId: signal.providerId,
      label: `${source.displayName} · ${entity.displayName} · ${signal.displayName}${unit}`,
    };
  });
  return streams as [Stream, Stream];
}

async function pick(page: Page, testId: string, option: string): Promise<void> {
  await page.getByTestId(testId).click();
  await page.getByRole('option', { name: option, exact: true }).click();
}

/** The entries of a ZIP archive, read from its central directory. */
function unzip(data: Buffer): Map<string, Buffer> {
  const end = data.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
  const entries = new Map<string, Buffer>();
  let offset = data.readUInt32LE(end + 16);
  for (let i = 0; i < data.readUInt16LE(end + 10); i++) {
    const method = data.readUInt16LE(offset + 10);
    const size = data.readUInt32LE(offset + 20);
    const nameLength = data.readUInt16LE(offset + 28);
    const local = data.readUInt32LE(offset + 42);
    const name = data.toString('utf8', offset + 46, offset + 46 + nameLength);
    const start = local + 30 + data.readUInt16LE(local + 26) + data.readUInt16LE(local + 28);
    const raw = data.subarray(start, start + size);
    entries.set(name, method === 8 ? inflateRawSync(raw) : raw);
    offset += 46 + nameLength + data.readUInt16LE(offset + 30) + data.readUInt16LE(offset + 32);
  }
  return entries;
}

test('compares two sources, zooms to raw, opens a parent report and exports with coverage', async ({
  page,
  launch,
}) => {
  const stack = await launch();
  const streams = await labels(stack.gateway.url);
  await page.goto(`${stack.app.url}/#/history`);
  await expectConnected(page);

  // Let both sources record for a while.
  await page.waitForTimeout(4_000);
  await page.getByTestId('history-streams').click();
  for (const stream of streams) {
    await page.getByRole('option', { name: stream.label, exact: true }).click();
  }
  await page.keyboard.press('Escape');
  await page.getByTestId('history-last-1').click();

  await test.step('buckets of both sources, with empty buckets before recording began', async () => {
    await pick(page, 'history-mode', 'Numeric buckets');
    await page.getByTestId('history-run').click();
    await expect(page.getByTestId('history-chart')).toHaveCount(2);
    await expect(page.getByTestId('history-coverage')).toBeVisible();
    await expect(page.locator('[data-testid="history-bucket"][data-empty="true"]').first()).toBeVisible();
  });

  await test.step('zooming a bucket range shows the raw observations of it', async () => {
    const buckets = page.getByTestId('history-chart').first().getByTestId('history-bucket');
    const filled = await buckets.evaluateAll((all) =>
      all.flatMap((bucket, i) => (bucket.getAttribute('data-empty') === 'false' ? [i] : [])),
    );
    expect(filled.length).toBeGreaterThan(1);
    await buckets.nth(filled[0] ?? 0).click();
    await buckets.nth(filled.at(-1) ?? 0).click({ modifiers: ['Shift'] });
    await page.getByTestId('history-zoom').click();
    await expect(page.getByTestId('history-row').first()).toBeVisible();
    for (const stream of streams) {
      await expect(page.getByTestId('history-row-stream').filter({ hasText: stream.label }).first()).toBeVisible();
    }
  });

  await test.step('an observation opens its parent report', async () => {
    const row = page.getByTestId('history-row').filter({ hasText: streams[1].label }).first();
    await row.getByTestId('history-open-parent').click();
    await expect(page.getByTestId('history-parent-provider')).toHaveText(streams[1].providerId);
    await expect(page.getByTestId('history-parent-schema')).toContainText('version');
    await expect(page.getByTestId('history-parent-catalog')).not.toBeEmpty();
    await expect(page.getByTestId('history-parent-received')).toHaveText(/^\d{4}-\d{2}-\d{2}T/);
    await expect(page.getByTestId('history-parent-payload')).toContainText('{');
  });

  await test.step('the downloaded export contains coverage', async () => {
    const downloading = page.waitForEvent('download');
    await page.getByTestId('history-export').click();
    const download = await downloading;
    const entries = unzip(await readFile(await download.path()));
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
