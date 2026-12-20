import { defineConfig } from '@playwright/test';

// The e2e suite starts its own gateway and preview server (see e2e/helpers.ts). It uses the system Microsoft Edge, so
// no browser download is needed.
export default defineConfig({
  testDir: 'e2e',
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 240_000,
  expect: { timeout: 15_000 },
  reporter: [['list']],
  use: {
    channel: 'msedge',
    headless: true,
    trace: 'retain-on-failure',
  },
});
