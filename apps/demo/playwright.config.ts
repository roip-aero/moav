import { defineConfig } from '@playwright/test';

// The e2e suite starts its own gateway and preview server (see e2e/support). It uses the system Microsoft Edge, so
// no browser download is needed. Every test has its own ports and storage, so files run side by side.
export default defineConfig({
  testDir: 'e2e',
  globalSetup: './e2e/support/global-setup.ts',
  fullyParallel: false,
  workers: 4,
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
