import vue from '@vitejs/plugin-vue';
import { defineConfig } from 'vitest/config';

// `@moav/client` resolves through the npm workspace to its built package; the `test` script builds it first. Vuetify is
// inlined so its stylesheet imports go through Vite.
export default defineConfig({
  plugins: [vue()],
  test: {
    include: ['test/**/*.test.ts'],
    environment: 'node',
    server: { deps: { inline: ['vuetify'] } },
  },
});
