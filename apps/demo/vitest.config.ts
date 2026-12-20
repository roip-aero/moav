import { fileURLToPath } from 'node:url';
import { defineConfig } from 'vitest/config';

export default defineConfig({
  resolve: {
    alias: {
      // Unit tests run without a prior `npm run build` (root `npm test` does not build), so they resolve the workspace
      // SDK from its sources instead of `dist/`. The application itself always imports the built package.
      '@moav/client': fileURLToPath(new URL('../../packages/client/src/index.ts', import.meta.url)),
    },
  },
  test: {
    include: ['test/**/*.test.ts'],
    environment: 'node',
  },
});
