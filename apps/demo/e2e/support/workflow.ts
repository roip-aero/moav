// The test of a workflow: the stack, a guard on the browser console and optional screenshots.
import { copyFile, mkdir } from 'node:fs/promises';
import path from 'node:path';
import type { Page } from '@playwright/test';
import { repoRoot } from './processes';
import { expect, test as base } from './stack';

export { expect };

export interface ConsoleGuard {
  /** Accepts console errors that the workflow provokes on purpose, for example by cutting the connection. */
  allow(...patterns: RegExp[]): void;
}

/** What a browser logs while its server is away. */
export const CONNECTION_LOSS = [
  /Failed to load resource: (net::ERR_|the server responded with a status of 50\d)/,
  /WebSocket connection to .* failed/,
  /WebSocket closed with status code/,
  /Connection disconnected with error/,
  /Failed to (complete negotiation|start the (connection|transport))/,
  /\/api\/v1\/.* net::ERR_/,
];

/** Fails the test on every uncaught exception and on every console error that was not allowed. */
export const test = base.extend<{ consoleGuard: ConsoleGuard }>({
  consoleGuard: [
    async ({ page, launch }, use) => {
      // Depending on `launch` makes the check below run before the stacks are gone.
      void launch;
      const allowed: RegExp[] = [];
      const errors: string[] = [];
      const exceptions: string[] = [];
      page.on('console', (message) => {
        if (message.type() === 'error') errors.push(`${message.text()} (${message.location().url})`);
      });
      page.on('pageerror', (error) => exceptions.push(String(error)));
      await use({ allow: (...patterns) => void allowed.push(...patterns) });
      expect(exceptions, 'uncaught exceptions').toEqual([]);
      expect(
        errors.filter((text) => !allowed.some((pattern) => pattern.test(text))),
        'console errors',
      ).toEqual([]);
    },
    { auto: true },
  ],
});

const SCREENSHOTS = path.join(repoRoot, 'docs/implementation/m8-screenshots');
/** A page longer than this is shown from its top. */
const MAX_HEIGHT = 1500;

/**
 * Saves the page as it is as `<name>.png` in the test's output folder, which git ignores, and with `MOAV_SCREENSHOTS=1`
 * also in `docs/implementation/m8-screenshots/`. The window grows to the length of the page, so fixed parts are drawn
 * once and nothing is cut.
 */
export async function evidence(page: Page, name: string, maxHeight = MAX_HEIGHT): Promise<void> {
  const viewport = page.viewportSize();
  if (!viewport) return;
  await expect(page.locator('.v-progress-circular:visible')).toHaveCount(0);
  await page.mouse.move(0, 0);
  await page.evaluate(() => {
    window.scrollTo(0, 0);
    // Lists start at their top; a table stays where the workflow scrolled it.
    for (const area of document.querySelectorAll('main *:not(:has(table))')) {
      if (area.scrollTop > 0) area.scrollTop = 0;
    }
  });
  const length = await page.evaluate(() => document.documentElement.scrollHeight);
  await page.setViewportSize({ width: viewport.width, height: Math.min(Math.max(length, viewport.height), maxHeight) });
  const file = base.info().outputPath(`${name}.png`);
  await page.screenshot({ path: file, animations: 'disabled' });
  await page.setViewportSize(viewport);
  if (process.env.MOAV_SCREENSHOTS === '1') {
    await mkdir(SCREENSHOTS, { recursive: true });
    await copyFile(file, path.join(SCREENSHOTS, `${name}.png`));
  }
}

/** Lets a live chart collect enough samples to show a shape. */
export async function fillCharts(page: Page): Promise<void> {
  await page.waitForTimeout(8_000);
}
