import { defineConfig } from 'vitest/config';

// `@moav/client` resolves through the npm workspace to its built package; the `test` script builds it first.
export default defineConfig({
  test: {
    include: ['test/**/*.test.ts'],
    environment: 'node',
  },
});
