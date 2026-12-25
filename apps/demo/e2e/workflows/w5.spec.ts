// Workflow 5: interrupt one source, then the client connection; restore each on its own; verify backfill, explicit gaps
// and the authoritative state of a request.
import {
  A,
  B,
  COMPARABLE,
  STATION,
  chooseOperation,
  expectAdvance,
  expectStatus,
  inputEditor,
  openWorkspace,
  runScenario,
  selectComparable,
  sourceCard,
  streamRow,
  submitRequest,
} from '../support/demo';
import { expectConnected } from '../support/stack';
import { CONNECTION_LOSS, evidence, expect, fillCharts, test } from '../support/workflow';

test('W5 recovers from a lost source and from a lost connection, each on its own', async ({
  page,
  launch,
  consoleGuard,
}) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/sources`);
  await expectConnected(page);
  const entries = (kind: string) => page.locator(`[data-testid="timeline-entry"][data-kind="${kind}"]`);
  const cardB = sourceCard(page, B);

  await test.step('one source is interrupted, the others go on', async () => {
    await runScenario(cardB, 'interrupted');
    await expect(cardB.getByTestId('source-state')).toHaveText('Interrupted');
    await expect(page.getByTestId('degraded-banner')).toContainText('Synthetic UAV B (interrupted)');
    for (const other of [A, STATION]) {
      await expect(sourceCard(page, other).getByTestId('source-state')).toHaveText('Active');
      await expectAdvance(sourceCard(page, other).getByTestId('source-last-data'));
    }
    await evidence(page, 'w5-source-interrupted');
  });

  await test.step('restored, it leaves an explicit gap', async () => {
    await runScenario(cardB, 'normal');
    await expect(cardB.getByTestId('source-state')).toHaveText('Active');
    await expect(page.getByTestId('degraded-banner')).toBeHidden();
    await expect(entries('gap').first()).toContainText('Synthetic UAV B: Gap: no observations');
    await expectAdvance(cardB.getByTestId('source-last-data'));
  });

  await test.step('the client connection is lost while a request runs', async () => {
    await openWorkspace(page, 'Operations');
    await chooseOperation(page, 'a.run-steps');
    await inputEditor(page).fill('{"steps": 20, "stepMs": 600}');
    await expectStatus(await submitRequest(page), 'running');
    await openWorkspace(page, 'Live');
    await selectComparable(page);
    await fillCharts(page);
    consoleGuard.allow(...CONNECTION_LOSS);
    stack.proxy.cut();
    await expect(page.getByTestId('live-degraded')).toContainText('last values stay visible', { timeout: 30_000 });
    await expect(page.getByTestId('degraded-banner')).toContainText('Connection');
    for (const { providerId, signalId } of COMPARABLE) {
      await expect(streamRow(page, providerId, signalId).getByTestId('stream-status')).toHaveText('interrupted');
      await expect(streamRow(page, providerId, signalId).getByTestId('value')).not.toBeEmpty();
    }
    await evidence(page, 'w5-connection-lost');
    // The request ends while nobody listens.
    await page.waitForTimeout(5_000);
  });

  await test.step('restored, live delivery is backfilled without a gap', async () => {
    stack.proxy.restore();
    await expectConnected(page);
    await expect(page.getByTestId('live-degraded')).toBeHidden({ timeout: 60_000 });
    for (const { providerId, signalId } of COMPARABLE) {
      const row = streamRow(page, providerId, signalId);
      await expect(row.getByTestId('stream-status')).toHaveText('live');
      await expect(row.getByTestId('stream-notice')).toHaveCount(0);
      await expectAdvance(row.getByTestId('received-timestamp'));
    }
  });

  await test.step('the request shows what the gateway recorded', async () => {
    await openWorkspace(page, 'Operations');
    const detail = page.getByTestId('request-detail');
    await expectStatus(detail, 'succeeded');
    await expect(detail.getByTestId('result')).toContainText('"completedSteps": 20');
    await expect(detail.getByTestId('event').last()).toHaveAttribute('data-status', 'succeeded');
  });

  await test.step('the timeline tells a loss of the connection from a loss of a source', async () => {
    await openWorkspace(page, 'Sources');
    for (const source of [A, B, STATION]) {
      await expectAdvance(sourceCard(page, source).getByTestId('source-last-data'));
    }
    stack.proxy.cut();
    const disconnects = entries('disconnect');
    await expect(disconnects.first()).toContainText('Client connection', { timeout: 30_000 });
    await expect(sourceCard(page, A).getByTestId('source-health')).toContainText('last known');
    stack.proxy.restore();
    await expectConnected(page);
    await expect(entries('reconnect').first()).toBeVisible();
    // Three streams recovered on Live during the first outage, and the three sources watched here during this one.
    await expect(entries('backfill')).toHaveCount(6, { timeout: 60_000 });
    await expect(entries('backfill').first()).toContainText('Backfill complete');
    await evidence(page, 'w5-recovery-timeline');
  });
});
