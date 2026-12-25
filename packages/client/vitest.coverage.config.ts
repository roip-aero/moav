// Branch coverage of the SDK sources, gated by scripts/coverage.mjs.
import { defineConfig, mergeConfig } from 'vitest/config';
import base from './vitest.config.ts';

export default mergeConfig(
  base,
  defineConfig({
    test: {
      coverage: {
        enabled: true,
        provider: 'v8',
        include: ['src/**/*.ts'],
        exclude: ['src/generated/**'],
        reporter: ['text-summary', 'json-summary'],
      },
    },
  }),
);
