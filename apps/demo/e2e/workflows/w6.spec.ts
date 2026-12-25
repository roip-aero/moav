// Workflow 6: restart with each standalone provider without changing the consumer; verify different metadata, typed
// handling of what no longer exists, and the operations each provider supports.
import { CommunicationClient, MoavSubscriptionError } from '@moav/client';
import {
  A,
  B,
  COMPARABLE,
  SOURCE_NAMES,
  STATION,
  expectAdvance,
  openWorkspace,
  runControl,
  selectComparable,
  signalBox,
  sourceCard,
  streamRow,
} from '../support/demo';
import { expectConnected } from '../support/stack';
import { CONNECTION_LOSS, evidence, expect, fillCharts, test } from '../support/workflow';

const STANDALONE = [
  // On its own, source A serves a fixture without operations unless told to simulate.
  {
    providerType: 'SyntheticUavA',
    providerId: A,
    env: { Provider__Dataset: 'Simulation' },
    shot: 'w6-standalone-uav-a',
  },
  { providerType: 'SyntheticUavB', providerId: B, env: {}, shot: 'w6-standalone-uav-b' },
  { providerType: 'GroundStation', providerId: STATION, env: {}, shot: 'w6-standalone-station' },
] as const;

test('W6 follows the gateway through every standalone provider in one page load', async ({
  page,
  launch,
  consoleGuard,
}) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const stack = await launch();
  let loads = 0;
  page.on('load', () => loads++);
  await page.goto(`${stack.app.url}/#/live`);
  await expectConnected(page);
  await selectComparable(page);
  consoleGuard.allow(...CONNECTION_LOSS);
  const revisions = new Set([await page.getByTestId('catalog-revision').getAttribute('title')]);

  for (const { providerType, providerId, env, shot } of STANDALONE) {
    const stream = COMPARABLE.find((s) => s.providerId === providerId);
    const foreign = COMPARABLE.find((s) => s.providerId !== providerId);
    if (!stream || !foreign) throw new Error(`No comparable stream of ${providerId}.`);

    await test.step(`${providerType}: other metadata`, async () => {
      await openWorkspace(page, 'Live');
      await stack.gateway.restart({ providerType, env });
      await expect(page.getByTestId('tree-source')).toHaveCount(1, { timeout: 60_000 });
      await expect(page.getByTestId('tree-source')).toContainText(SOURCE_NAMES[providerId] ?? '');
      await expectConnected(page);
      await expect(page.getByTestId('health-summary')).toHaveText('healthy · 1/1 sources');
      const revision = await page.getByTestId('catalog-revision').getAttribute('title');
      expect(revisions).not.toContain(revision);
      revisions.add(revision);
    });

    await test.step(`${providerType}: nothing of another provider is kept or accepted`, async () => {
      await expect(streamRow(page, foreign.providerId, foreign.signalId)).toHaveCount(0);
      const client = new CommunicationClient({ baseUrl: stack.gateway.url, applicationId: 'w6' });
      try {
        await client.connect();
        const entityId = foreign.providerId === A ? 'unit-a' : 'unit-b';
        const refused = await client
          .subscribeSignals({ streams: [{ providerId: foreign.providerId, entityId, signalId: foreign.signalId }] })
          .then(
            () => undefined,
            (error: unknown) => error,
          );
        expect(refused).toBeInstanceOf(MoavSubscriptionError);
        expect((refused as MoavSubscriptionError).rejections.length).toBeGreaterThan(0);
      } finally {
        await client.dispose();
      }
    });

    await test.step(`${providerType}: live values`, async () => {
      await signalBox(page, stream.providerId, stream.signalId).check();
      const row = streamRow(page, stream.providerId, stream.signalId);
      await expect(row.getByTestId('stream-status')).toHaveText('live');
      await expectAdvance(row.getByTestId('value'));
      await fillCharts(page);
      await evidence(page, shot);
    });

    await test.step(`${providerType}: its own operations`, async () => {
      await openWorkspace(page, 'Operations');
      await expect(page.getByTestId('operation-source')).toHaveCount(1);
      const owners = await page
        .getByTestId('operation')
        .evaluateAll((all) => [...new Set(all.map((o) => o.getAttribute('data-provider')))]);
      expect(owners).toEqual([providerId]);
      await expect(page.getByTestId('operation')).toHaveCount(providerId === A ? 13 : 8);
      await openWorkspace(page, 'Sources');
      await expect(page.getByTestId('source-card')).toHaveCount(1);
      const request = await runControl(sourceCard(page, providerId), 'statistics');
      await expect(request.getByTestId('request-result')).toContainText('"emitted"');
    });
  }
  expect(loads, 'page loads').toBe(1);
});
