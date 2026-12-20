import { defineConfig } from 'vitest/config';

export default defineConfig({
  test: {
    include: ['test/**/*.test.ts'],
    testTimeout: 15_000,
    hookTimeout: 15_000,
    // The integration suite owns one gateway process; run files sequentially so it never competes for CPU with itself.
    fileParallelism: false,
  },
});
