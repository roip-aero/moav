// The demo as Compose serves it: global setup builds and starts deploy/compose.yaml under its own project name and
// removes it afterwards. It needs Docker and never falls back to anything else (see playwright.local.config.ts).
import { defineConfig } from '@playwright/test';

export default defineConfig({
  testDir: '.',
  globalSetup: './support/global-setup.ts',
  // The specs stop and start the one gateway, so they take turns.
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 240_000,
  expect: { timeout: 30_000 },
  reporter: [['list']],
  use: {
    // The system browser, as in apps/demo; no download needed.
    channel: process.env.MOAV_E2E_CHANNEL || 'msedge',
    headless: true,
    trace: 'retain-on-failure',
  },
});
