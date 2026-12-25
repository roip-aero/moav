// Workflow 1: discover, subscribe, verify snapshot and live values, release all interests, across the three sources.
import {
  COMPARABLE,
  SOURCE_NAMES,
  expectAdvance,
  openWorkspace,
  runControl,
  selectComparable,
  signalBox,
  sourceCard,
  streamRow,
} from '../support/demo';
import { expectConnected } from '../support/stack';
import { evidence, expect, fillCharts, test } from '../support/workflow';

test('W1 discovers three sources, shows snapshot and live values, and releases every interest', async ({
  page,
  launch,
}) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const stack = await launch();
  const subscribed: string[] = [];
  const released: string[] = [];
  page.on('websocket', (socket) =>
    socket.on('framesent', ({ payload }) => {
      for (const message of String(payload).split('\u001e')) {
        const target = /"target":"(\w+)"/.exec(message)?.[1] ?? '';
        if (/^Subscribe(Signals|Reports)$/.test(target)) subscribed.push(target);
        if (/^Unsubscribe/.test(target)) released.push(target);
      }
    }),
  );
  await page.goto(`${stack.app.url}/#/live`);
  await expectConnected(page);

  await test.step('discover', async () => {
    await expect(page.getByTestId('tree-source')).toHaveCount(3);
    for (const name of Object.values(SOURCE_NAMES)) {
      await expect(page.getByTestId('tree-source').filter({ hasText: name })).toBeVisible();
    }
    await page.getByTestId('tree-search').locator('input').fill('queue');
    await expect(page.getByTestId('tree-source')).toHaveCount(1);
    await page.getByTestId('tree-search').locator('input').fill('');
    await expect(page.getByTestId('tree-source')).toHaveCount(3);
  });

  await test.step('the snapshot shows the last value of a source that sends nothing', async () => {
    const [first] = COMPARABLE;
    await openWorkspace(page, 'Sources');
    await runControl(sourceCard(page, first.providerId), 'pause');
    await openWorkspace(page, 'Live');
    await signalBox(page, first.providerId, first.signalId).check();
    const row = streamRow(page, first.providerId, first.signalId);
    await expect(row.getByTestId('value')).toHaveText(/^\d+$/);
    await expect(row.getByTestId('delivery')).toContainText('snapshot');
    await openWorkspace(page, 'Sources');
    await runControl(sourceCard(page, first.providerId), 'resume');
    await openWorkspace(page, 'Live');
    await expect(row.getByTestId('delivery')).not.toContainText('snapshot');
  });

  await test.step('live values of all sources advance on one chart per unit', async () => {
    await selectComparable(page);
    await page.locator('[data-testid="report-toggle"][data-report="a.overview"]').click();
    for (const { providerId, signalId } of COMPARABLE) {
      const row = streamRow(page, providerId, signalId);
      await expect(row.getByTestId('unit')).toHaveText('count');
      await expect(row.getByTestId('validity')).toHaveText('valid');
      await expect(row.getByTestId('freshness')).toHaveText('fresh');
      await expect(row.getByTestId('delivery')).toContainText('every observation');
      await expectAdvance(row.getByTestId('received-timestamp'));
      await expectAdvance(row.getByTestId('value'));
    }
    await expect(page.getByTestId('unit-chart')).toHaveCount(1);
    await expect(page.getByTestId('chart-series')).toHaveCount(3);
    await expect(page.getByTestId('report-card').getByTestId('report-status')).toHaveText('live');
    await fillCharts(page);
    await evidence(page, 'w1-live-three-sources');
  });

  await test.step('release all interests', async () => {
    const interests = subscribed.length;
    expect(interests).toBeGreaterThanOrEqual(4);
    await page.getByTestId('remove-all').click();
    await expect(page.getByTestId('stream-row')).toHaveCount(0);
    await expect(page.getByTestId('report-card')).toHaveCount(0);
    await expect(page.getByTestId('no-stream')).toBeVisible();
    for (const { providerId, signalId } of COMPARABLE) {
      await expect(signalBox(page, providerId, signalId)).not.toBeChecked();
    }
    // The gateway was told about each of them.
    await expect.poll(() => released.length).toBe(interests);
  });
});
