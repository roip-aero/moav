import vue from '@vitejs/plugin-vue';
import { defineConfig } from 'vite';
import type { ProxyOptions } from 'vite';

/** Gateway that the dev and preview servers proxy to, so the browser only talks to its own origin (no CORS). */
const DEFAULT_GATEWAY_URL = 'http://127.0.0.1:5080';

export function gatewayProxy(target: string): Record<string, ProxyOptions> {
  return {
    '/api': { target, changeOrigin: true },
    '/hubs': { target, changeOrigin: true, ws: true },
  };
}

export default defineConfig(() => {
  const target = process.env.MOAV_GATEWAY_URL || DEFAULT_GATEWAY_URL;
  return {
    plugins: [vue()],
    server: { host: '127.0.0.1', port: 5173, proxy: gatewayProxy(target) },
    preview: { host: '127.0.0.1', port: 4173, proxy: gatewayProxy(target) },
  };
});
