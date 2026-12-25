// Workflow 7: saturate one consumer during a burst; verify that the others go on, that resources stay bounded, that
// telemetry shows the burst, and that the slow consumer recovers. scripts/m8-walkthrough.mjs covers the reference BFF.
import { CommunicationClient, MoavDeliveryGapError } from '@moav/client';
import type { SignalSubscription } from '@moav/client';
import type { Page } from '@playwright/test';
import {
  A,
  COMPARABLE,
  countOf,
  expectAdvance,
  openWorkspace,
  runControl,
  runScenario,
  selectComparable,
  sourceCard,
  streamRow,
} from '../support/demo';
import { startTcpProxy } from '../support/proxy';
import { expectConnected } from '../support/stack';
import { evidence, expect, test } from '../support/workflow';

const NUMERIC = ['a.level', 'a.reading-x', 'a.available', 'a.phase'];
const SLOW_SUBSCRIPTIONS = 12;
/** Observations the gateway holds for one subscription; what a slow consumer can cost it. */
const QUEUE = 1_000;
const RESPONSE_LIMIT_MS = 1_000;

function subscribeAll(client: CommunicationClient): Promise<SignalSubscription> {
  return client.subscribeSignals({
    streams: NUMERIC.map((signalId) => ({ providerId: A, entityId: 'unit-a', signalId })),
    delivery: 'everyObservation',
    includeSnapshot: true,
  });
}

/** Time from a click on the theme button until the page has been drawn in the other theme. */
function themeSwitchMs(page: Page): Promise<number> {
  return page.evaluate(
    () =>
      new Promise<number>((resolve) => {
        const app = document.querySelector('.v-application');
        const before = app?.className;
        const started = performance.now();
        document.querySelector<HTMLElement>('[data-testid="theme-toggle"]')?.click();
        const look = (): void => {
          if (app?.className !== before) resolve(performance.now() - started);
          else requestAnimationFrame(look);
        };
        requestAnimationFrame(look);
      }),
  );
}

test('W7 keeps the UI responsive and without gaps while a slow consumer falls behind in a burst', async ({
  page,
  launch,
}) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const stack = await launch({ env: { Ingestion__SubscriptionQueueCapacity: String(QUEUE) } });
  await page.goto(`${stack.app.url}/#/live`);
  await expectConnected(page);
  await selectComparable(page);

  // The second consumer has a connection of its own, which stops reading.
  const slowLine = await startTcpProxy(stack.gateway.port);
  const slow = new CommunicationClient({ baseUrl: slowLine.url, applicationId: 'w7-slow' });
  // Drives the burst, so that the UI under test only watches.
  const driver = new CommunicationClient({ baseUrl: stack.gateway.url, applicationId: 'w7-driver' });
  const control = async (operationId: string, input: Record<string, unknown>): Promise<void> => {
    const outcome = await driver.execute({
      providerId: A,
      operationId,
      operationVersion: 1,
      idempotencyKey: `${operationId}-${Date.now()}`,
      input: input as never,
    });
    expect(outcome.status, operationId).toBe('succeeded');
  };

  try {
    await driver.connect();
    await slow.connect();
    // Enough traffic to fill the socket buffers on the way, so that the gateway's own queue is what overflows.
    const handles = await Promise.all(Array.from({ length: SLOW_SUBSCRIPTIONS }, () => subscribeAll(slow)));
    let received = 0;
    for (const handle of handles) handle.onBatch((batch) => (received += batch.observations.length));
    await expect.poll(() => received).toBeGreaterThan(0);
    const gaps: MoavDeliveryGapError[] = [];
    for (const handle of handles) {
      void handle.closed.then(({ error }) => {
        if (error instanceof MoavDeliveryGapError) gaps.push(error);
      });
    }

    await test.step('one consumer stops reading while the source bursts', async () => {
      await control('a.sim.scenario', { scenario: 'burst' });
      await control('a.sim.speed', { speed: 20 });
      slowLine.stall();
      // The gateway drops a consumer that blocks a send for ten seconds, so this one reads again before that.
      const resume = Date.now() + 6_000;
      const responses: number[] = [];
      for (let i = 0; i < 12; i++) {
        responses.push(await themeSwitchMs(page));
        await page.waitForTimeout(1_000);
        if (Date.now() > resume) slowLine.resume();
      }
      expect(Math.max(...responses), `theme switches took ${responses.map(Math.round).join(', ')} ms`).toBeLessThan(
        RESPONSE_LIMIT_MS,
      );
    });

    await test.step('the UI lost nothing', async () => {
      for (const { providerId, signalId } of COMPARABLE) {
        const row = streamRow(page, providerId, signalId);
        await expect(row.getByTestId('stream-status')).toHaveText('live');
        await expect(row.getByTestId('stream-notice')).toHaveCount(0);
        await expect(row.getByTestId('stream-error')).toHaveCount(0);
        await expectAdvance(row.getByTestId('received-timestamp'));
      }
      await expect(page.getByTestId('truncation')).toHaveCount(0);
      await expect(page.getByTestId('health-summary')).toHaveText('healthy · 3/3 sources');
      await evidence(page, 'w7-live-during-burst');
    });

    await test.step('the slow consumer is told what it lost, and recovers', async () => {
      await control('a.sim.speed', { speed: 1 });
      await control('a.sim.scenario', { scenario: 'normal' });
      await expect.poll(() => gaps.length, { timeout: 45_000 }).toBeGreaterThan(0);
      expect(Number(gaps[0]?.gap.lost)).toBeGreaterThan(0);
      await Promise.all(handles.map((handle) => handle.unsubscribe().catch(() => undefined)));
      const again = await subscribeAll(slow);
      const snapshot = await again.snapshot;
      expect(snapshot).toHaveLength(NUMERIC.length);
      let fresh = 0;
      again.onBatch((batch) => (fresh += batch.observations.length));
      await expect.poll(() => fresh).toBeGreaterThan(NUMERIC.length);
      expect(again.deliveryGaps).toHaveLength(0);
      await again.unsubscribe();
    });

    await test.step('telemetry shows the burst at its source', async () => {
      await openWorkspace(page, 'Sources');
      const a = sourceCard(page, A);
      await expect(a.getByTestId('source-state')).toHaveText('Active');
      await expect.poll(() => countOf(a, 'emitted')).toBeGreaterThan(3 * QUEUE);
      const quiet = sourceCard(page, COMPARABLE[1].providerId);
      expect(await countOf(quiet, 'emitted')).toBeLessThan(await countOf(a, 'emitted'));
      await runScenario(a, 'normal');
      await runControl(a, 'statistics');
      await evidence(page, 'w7-burst-telemetry');
    });
  } finally {
    await Promise.all([slow.dispose(), driver.dispose()]);
    await slowLine.stop();
  }
});
