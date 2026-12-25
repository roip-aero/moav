// No page scrolls sideways, wide content scrolls inside its container and the navigation stays reachable.
import type { Page } from '@playwright/test';
import {
  COMPARABLE,
  WORKSPACES,
  chooseOperation,
  openWorkspace,
  pickStreams,
  runControl,
  selectComparable,
  sidewaysScroll,
  sourceCard,
  submitRequest,
} from './support/demo';
import { expectConnected } from './support/stack';
import { evidence, expect, fillCharts, test } from './support/workflow';

const VIEWPORTS = [
  { width: 390, height: 844 },
  { width: 768, height: 1024 },
  { width: 1440, height: 900 },
] as const;

/** Elements that reach past the window without a scrolling container around them. */
function escaping(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const contained = (element: Element): boolean => {
      for (let e = element.parentElement; e; e = e.parentElement) {
        if (/auto|scroll|hidden|clip/.test(getComputedStyle(e).overflowX)) return true;
      }
      return false;
    };
    return [...document.querySelectorAll('main *')]
      .filter((e) => e.getBoundingClientRect().right > window.innerWidth + 1 && !contained(e))
      .map((e) => `${e.tagName}.${e.className.toString()}`);
  });
}

test('every workspace fits a phone, a tablet and a desktop', async ({ page, launch }) => {
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/live`);
  await expectConnected(page);

  await test.step('fill every workspace', async () => {
    await selectComparable(page);
    await page.getByTestId('report-toggle').first().click();
    await openWorkspace(page, 'History');
    await pickStreams(page, [COMPARABLE[0].label, COMPARABLE[2].label]);
    await page.getByTestId('history-last-1').click();
    await page.getByTestId('history-run').click();
    await page.getByTestId('history-open-parent').first().click();
    await expect(page.getByTestId('history-parent-provider')).toBeVisible();
    await openWorkspace(page, 'Operations');
    await chooseOperation(page, 'a.acknowledge');
    await submitRequest(page);
    await openWorkspace(page, 'Sources');
    await runControl(sourceCard(page, COMPARABLE[0].providerId), 'statistics');
  });

  for (const viewport of VIEWPORTS) {
    await test.step(`${viewport.width}x${viewport.height}`, async () => {
      await page.setViewportSize(viewport);
      // The layout follows the window a moment later: below 960 px the navigation is behind a button.
      await expect(page.getByTestId('nav-toggle')).toBeVisible({ visible: viewport.width < 960 });
      for (const workspace of WORKSPACES) {
        await openWorkspace(page, workspace);
        if (workspace === 'Live') await expect(page.getByTestId('stream-row')).toHaveCount(3);
        if (workspace === 'History') await expect(page.getByTestId('history-row').first()).toBeVisible();
        await expect.poll(() => sidewaysScroll(page), `${workspace} at ${viewport.width}`).toBe(0);
        expect(await escaping(page), `${workspace} at ${viewport.width}`).toEqual([]);
      }
      if (viewport.width === 390) {
        await openWorkspace(page, 'History');
        // The table is wider than its container, which scrolls.
        const table = page.getByRole('region', { name: 'Raw observations' }).last();
        expect(await table.evaluate((e) => e.scrollWidth - e.clientWidth)).toBeGreaterThan(0);
        await table.evaluate((e) => (e.scrollLeft = 80));
        expect(await table.evaluate((e) => e.scrollLeft)).toBe(80);
        await openWorkspace(page, 'Live');
        await expect(page.getByTestId('chart-series')).toHaveCount(3);
        await fillCharts(page);
        await evidence(page, 'narrow-live', 1900);
      }
    });
  }
});
