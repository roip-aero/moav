// The served demo and a way to take its gateway away: Compose stops the container, the local stack blocks its proxy.
import { test as base, expect } from '@playwright/test';
import { createStack } from '../../../apps/demo/e2e/support/stack';
import { composeProject, json, waitFor } from '../../../scripts/compose-lib.mjs';

export { expect };

export interface ServedDemo {
  readonly url: string;
  stopGateway(): Promise<void>;
  /** Idempotent; resolves once the gateway serves the catalog through the demo origin again. */
  startGateway(): Promise<void>;
}

export const test = base.extend<{ demo: ServedDemo }>({
  // Playwright requires the destructuring pattern even when a fixture needs no other fixture.
  // eslint-disable-next-line no-empty-pattern
  demo: async ({}, use) => {
    if (process.env.MOAV_E2E_STACK === 'local') {
      const stack = await createStack();
      try {
        await use({
          url: stack.app.url,
          stopGateway: async () => stack.proxy.cut(),
          startGateway: async () => stack.proxy.restore(),
        });
      } finally {
        await stack.dispose();
      }
      return;
    }

    const stack = composeProject(
      String(process.env.MOAV_E2E_PROJECT),
      JSON.parse(String(process.env.MOAV_E2E_PORTS)) as Record<string, string>,
    );
    let stopped = false;
    const demo: ServedDemo = {
      url: stack.demoUrl,
      async stopGateway() {
        stopped = true;
        await stack.run(['stop', 'gateway']);
      },
      async startGateway() {
        await stack.run(['start', 'gateway']);
        await waitFor('The gateway behind the demo', () => json(`${stack.demoUrl}/api/v1/catalog`));
        stopped = false;
      },
    };
    try {
      await use(demo);
    } finally {
      // A failed test must not leave the next one without a gateway.
      if (stopped) await demo.startGateway();
    }
  },
});
