/** Application identifier sent to the gateway with every request (`X-Moav-Application-Id`). */
export const APPLICATION_ID = 'moav-demo';

/**
 * Gateway base URL. By default the application talks to its own origin, where the Vite dev or preview server proxies
 * `/api` and `/hubs` to the gateway, so the browser never needs CORS. `VITE_MOAV_BASE_URL` overrides it at build time
 * (the gateway must then accept the page's origin).
 */
export function resolveBaseUrl(configured: string | undefined, origin: string): string {
  const value = configured?.trim();
  return value ? value : origin;
}
