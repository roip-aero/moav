// Workflow 4: discover an operation, validate JSON, observe durable acceptance and the terminal result; repeat for
// rejection, cancellation, timeout and invalid output.
import {
  B,
  chooseOperation,
  expectStatus,
  inputEditor,
  openWorkspace,
  runScenario,
  sourceCard,
  submitRequest,
} from '../support/demo';
import { expectConnected } from '../support/stack';
import { evidence, expect, test } from '../support/workflow';

test('W4 validates, submits and follows a request to each kind of ending', async ({ page, launch, consoleGuard }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const stack = await launch();
  await page.goto(`${stack.app.url}/#/operations`);
  await expectConnected(page);

  await test.step('discover and validate', async () => {
    await expect(page.getByTestId('operation-source')).toHaveCount(3);
    await chooseOperation(page, 'a.run-steps');
    await inputEditor(page).fill('{"steps": 999');
    await expect(page.getByTestId('violations')).toContainText('Not valid JSON');
    await inputEditor(page).fill('{"steps": 999, "stepMs": 200}');
    await expect(page.getByTestId('violations')).toContainText('/steps violates maximum');
    await expect(page.getByTestId('submit')).toBeDisabled();
    await inputEditor(page).fill('{"steps": 4, "stepMs": 400}');
    await expect(page.getByTestId('violations')).toBeHidden();
  });

  await test.step('durable acceptance, progress and success', async () => {
    const detail = await submitRequest(page);
    const id = (await detail.getAttribute('data-request')) ?? '';
    // The gateway's ledger has the request before it has ended.
    const response = await fetch(`${stack.gateway.url}/api/v1/requests/${id}`);
    expect(response.status).toBe(200);
    await expect(detail.getByTestId('progress')).toContainText('%');
    await expectStatus(detail, 'succeeded');
    await expect(detail.getByTestId('result')).toContainText('"completedSteps": 4');
    await expect(detail.getByTestId('event').first()).toHaveAttribute('data-status', 'accepted');
    await expect(detail.getByTestId('event').last()).toHaveAttribute('data-status', 'succeeded');
  });

  await test.step('cancellation', async () => {
    await inputEditor(page).fill('{"steps": 20, "stepMs": 1000}');
    const detail = await submitRequest(page);
    await expectStatus(detail, 'running');
    await expect(detail.getByTestId('progress')).toContainText('%');
    await evidence(page, 'w4-request-running');
    await detail.getByTestId('cancel').click();
    await expectStatus(detail, 'cancelled');
  });

  await test.step('timeout', async () => {
    await page.getByTestId('timeout').locator('input').fill('500');
    const detail = await submitRequest(page);
    await expectStatus(detail, 'timedOut');
  });

  await test.step('invalid output', async () => {
    await chooseOperation(page, 'a.invalid-output');
    const detail = await submitRequest(page);
    await expectStatus(detail, 'invalidOutput');
    await expect(detail.getByTestId('request-error')).toContainText('PROVIDER_OUTPUT_INVALID');
  });

  await test.step('rejection by the gateway', async () => {
    await openWorkspace(page, 'Sources');
    await runScenario(sourceCard(page, B), 'interrupted');
    await expect(sourceCard(page, B).getByTestId('source-state')).toHaveText('Interrupted');
    await openWorkspace(page, 'Operations');
    // The refusal is an HTTP error, which the browser logs.
    consoleGuard.allow(/status of (409|503).*\/api\/v1\/requests/);
    await chooseOperation(page, 'b.sim.pause');
    await page.getByTestId('submit').click();
    const submission = page.getByTestId('submission');
    await expect(submission.getByTestId('status')).toHaveAttribute('data-status', 'rejected');
    await expect(submission).toContainText('did not accept');
    await expect(page.getByTestId('request-row')).toHaveCount(4);
    await evidence(page, 'w4-request-endings');
  });
});
