import AxeBuilder from '@axe-core/playwright';
import type { Locator, Page } from '@playwright/test';
import {
  A,
  B,
  COMPARABLE,
  WORKSPACES,
  chooseOperation,
  expectAdvance,
  expectStatus,
  inputEditor,
  openWorkspace,
  pick,
  pickStreams,
  runScenario,
  selectComparable,
  sourceCard,
  streamRow,
} from './support/demo';
import { expectConnected } from './support/stack';
import { evidence, expect, fillCharts, test } from './support/workflow';

async function expectAccessible(page: Page, what: string): Promise<void> {
  // Colours fade for a moment after a theme or state change; contrast is judged once they have settled.
  await page.waitForTimeout(500);
  const { violations } = await new AxeBuilder({ page }).analyze();
  const serious = violations
    .filter((v) => v.impact === 'serious' || v.impact === 'critical')
    .map((v) => `${v.id}: ${v.nodes.map((n) => `${n.target.join(' ')} ${n.any[0]?.message ?? ''}`).join('; ')}`);
  expect(serious, what).toEqual([]);
}

/** Form controls without an accessible name. */
function unlabelled(page: Page): Promise<string[]> {
  return page.evaluate(() =>
    [...document.querySelectorAll<HTMLInputElement>('input, select, textarea')]
      .filter((e) => e.getClientRects().length && e.getAttribute('aria-hidden') !== 'true')
      .filter((e) => !e.labels?.length && !e.getAttribute('aria-label') && !e.getAttribute('aria-labelledby'))
      .map((e) => e.outerHTML.slice(0, 120)),
  );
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

/** The visible select fields are these, and each combobox of one (its frame and its input) is named by its label. */
async function expectSelectsNamedByLabel(page: Page, labels: readonly string[]): Promise<void> {
  const shown: string[] = [];
  for (const field of await page.locator('.v-select').filter({ visible: true }).all()) {
    const label = (await field.locator('.v-field-label').first().textContent())?.trim() ?? '';
    shown.push(label);
    const boxes = await field.locator('[role="combobox"]').all();
    expect(boxes.length, label).toBeGreaterThan(0);
    for (const box of boxes) await expect(box).toHaveAccessibleName(label, { timeout: 1_000 });
  }
  expect(shown).toEqual(labels);
}

test.use({ contextOptions: { reducedMotion: 'reduce' } });

for (const viewport of [
  { width: 375, height: 812 },
  { width: 1440, height: 900 },
]) {
  test(`names every control at ${viewport.width}x${viewport.height}`, async ({ page, launch }) => {
    const stack = await launch();
    await page.setViewportSize(viewport);
    await page.goto(`${stack.app.url}/#/live`);
    await expectConnected(page);
    await expect(page.getByTestId('tree-source')).toHaveCount(3);

    for (const workspace of WORKSPACES) {
      await test.step(workspace, async () => {
        await openWorkspace(page, workspace);
        await expectNamedControls(page, workspace);
      });
    }

    await test.step('History, every select', async () => {
      await openWorkspace(page, 'History');
      await pickStreams(page, [COMPARABLE[0].label]);
      await pick(page, 'history-mode', 'Numeric buckets');
      await expectNamedControls(page, 'History with a selection');
      await expectSelectsNamedByLabel(page, [
        'Streams',
        'Mode',
        'Buckets',
        'Time basis',
        'Quality policy',
        'Duplicate observations',
        'Late (out of order) observations',
        'No source time observations',
        'Format',
      ]);
    });

    await test.step('Operations with a target', async () => {
      await openWorkspace(page, 'Operations');
      await chooseOperation(page, 'a.run-steps');
      await expectNamedControls(page, 'Operations with a form');
      await expectSelectsNamedByLabel(page, ['Target entity (optional)']);
    });
  });
}

for (const theme of ['light', 'dark'] as const) {
  test(`has no serious accessibility violations in the ${theme} theme`, async ({ page, launch }) => {
    const stack = await launch();
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.emulateMedia({ colorScheme: theme, reducedMotion: 'reduce' });
    await page.goto(`${stack.app.url}/#/live`);
    await expectConnected(page);
    await expect(page.locator('.v-application')).toHaveClass(new RegExp(`v-theme--${theme}`));

    for (const workspace of WORKSPACES) {
      await test.step(`${workspace}, empty`, async () => {
        await openWorkspace(page, workspace);
        await expectAccessible(page, `${workspace}, empty`);
        expect(await unlabelled(page)).toEqual([]);
      });
    }

    await test.step('Live with charts and a report', async () => {
      await openWorkspace(page, 'Live');
      await selectComparable(page);
      await page.getByTestId('report-toggle').first().click();
      await expect(page.getByTestId('report-payload').first()).toContainText('{');
      await expectAccessible(page, 'Live');
      if (theme === 'dark') {
        await fillCharts(page);
        await evidence(page, 'dark-live');
      }
    });

    await test.step('History with buckets, raw observations and a report', async () => {
      await openWorkspace(page, 'History');
      await pickStreams(page, [COMPARABLE[0].label, COMPARABLE[1].label]);
      await page.getByTestId('history-last-1').click();
      await pick(page, 'history-mode', 'Numeric buckets');
      await page.getByTestId('history-run').click();
      const chart = page.getByTestId('history-chart').first();
      await expect(chart).toBeVisible();
      // The chart is also a table.
      await chart.getByText('Bucket table').click();
      await expect(chart.getByRole('table').getByRole('row')).toHaveCount(61);
      await expectAccessible(page, 'History, buckets');
      await pick(page, 'history-mode', 'Raw observations');
      await page.getByTestId('history-run').click();
      await page.getByTestId('history-open-parent').first().click();
      await expect(page.getByTestId('history-parent-provider')).toBeVisible();
      await expectAccessible(page, 'History, raw');
      expect(await unlabelled(page)).toEqual([]);
    });

    await test.step('Operations with an invalid input and a finished request', async () => {
      await openWorkspace(page, 'Operations');
      await chooseOperation(page, 'a.fail');
      await page.getByTestId('submit').click();
      await expectStatus(page.getByTestId('request-detail'), 'failed');
      await chooseOperation(page, 'a.run-steps');
      await inputEditor(page).fill('{"steps": 999}');
      await expect(page.getByTestId('violations')).toBeVisible();
      await expectAccessible(page, 'Operations');
      expect(await unlabelled(page)).toEqual([]);
    });

    await test.step('Sources with an interrupted source', async () => {
      await openWorkspace(page, 'Sources');
      await runScenario(sourceCard(page, B), 'interrupted');
      await expect(page.getByTestId('degraded-banner')).toBeVisible();
      await expect(page.getByTestId('timeline-entry').first()).toBeVisible();
      await expectAccessible(page, 'Sources');
      if (theme === 'dark') await evidence(page, 'dark-sources');
    });
  });
}

test('announces changes of state, but not every sample', async ({ page, launch }) => {
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/live`);
  await expectConnected(page);
  await selectComparable(page);
  const announcer = page.getByTestId('announcer');
  await expect(announcer).toHaveAttribute('aria-live', 'polite');
  await expect(announcer).toHaveText('Sample level, Review score, Queue depth: live.');

  // Counts what a screen reader would be told while samples arrive.
  await page.evaluate(() => {
    const seen = window as unknown as { announced: number };
    seen.announced = 0;
    const observer = new MutationObserver((records) => (seen.announced += records.length));
    const regions = '[aria-live]:not([aria-live="off"]), [role="status"], [role="alert"], [role="log"]';
    for (const region of document.querySelectorAll(regions)) {
      observer.observe(region, { subtree: true, childList: true, characterData: true });
    }
  });
  const received = streamRow(page, A, COMPARABLE[0].signalId).getByTestId('received-timestamp');
  for (let i = 0; i < 5; i++) await expectAdvance(received);
  expect(await page.evaluate(() => (window as unknown as { announced: number }).announced)).toBe(0);
  // A chart names itself and says how its earlier values are read.
  await expect(page.getByTestId('unit-chart').getByRole('slider')).toHaveAccessibleName(
    /count over receipt time.*Arrow keys/,
  );
});

/** Presses Tab until the target has the focus, checking that the focus is visible on it. */
async function tabTo(page: Page, target: Locator): Promise<void> {
  for (let i = 0; i < 150; i++) {
    await page.keyboard.press('Tab');
    if (await target.evaluate((e) => e === document.activeElement)) {
      const visible = await target.evaluate((e) => {
        // A text field shows the focus on its frame.
        const shown = [e, e.closest('.v-field')].filter((x): x is Element => x !== null);
        return shown.some((x) => {
          const style = getComputedStyle(x);
          return style.outlineStyle !== 'none' && parseFloat(style.outlineWidth) >= 2;
        });
      });
      expect(visible, 'the focus is visible').toBe(true);
      return;
    }
  }
  throw new Error(`Tab does not reach ${String(target)}.`);
}

test('selects a stream, submits a request and cancels it with the keyboard alone', async ({ page, launch }) => {
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/live`);
  await expectConnected(page);
  await expect(page.getByTestId('tree-source')).toHaveCount(3);

  await test.step('skip the navigation', async () => {
    await page.keyboard.press('Tab');
    await expect(page.getByRole('button', { name: 'Skip to content' })).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.locator('main')).toBeFocused();
  });

  await test.step('select a stream', async () => {
    const box = page.locator(`input[data-signal="${COMPARABLE[0].signalId}"]`);
    await tabTo(page, box);
    await page.keyboard.press('Space');
    await expect(box).toBeChecked();
    await expect(streamRow(page, A, COMPARABLE[0].signalId).getByTestId('stream-status')).toHaveText('live');
  });

  await test.step('submit a request', async () => {
    await tabTo(page, page.getByRole('link', { name: 'Operations' }));
    await page.keyboard.press('Enter');
    await expect(page.getByRole('heading', { level: 1 })).toHaveText('Operations');
    await tabTo(page, page.locator('[data-operation="a.run-steps"]'));
    await page.keyboard.press('Enter');
    await expect(inputEditor(page)).toBeVisible();
    await tabTo(page, inputEditor(page));
    await page.keyboard.press('Control+A');
    await page.keyboard.insertText('{"steps": 20, "stepMs": 1000}');
    await tabTo(page, page.getByTestId('submit'));
    await page.keyboard.press('Enter');
    await expectStatus(page.getByTestId('request-detail'), 'running');
  });

  await test.step('cancel it', async () => {
    await tabTo(page, page.getByTestId('cancel'));
    await page.keyboard.press('Enter');
    await expectStatus(page.getByTestId('request-detail'), 'cancelled');
    await expect(page.getByTestId('announcer')).toContainText('Cancelled');
  });
});
