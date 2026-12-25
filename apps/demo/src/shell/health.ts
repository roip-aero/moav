import type { SystemHealth } from '@moav/client';

/** Activities of a connected source that mean it is not working as it should (an intentional pause is not one). */
const TROUBLED_ACTIVITY: readonly string[] = ['silent', 'degraded', 'unavailable'];

/** One line for the app bar. */
export function healthSummary(health: SystemHealth | null): string {
  if (!health) {
    return 'health unknown';
  }
  const working = health.sources.filter(
    (s) => s.connectivity === 'connected' && !TROUBLED_ACTIVITY.includes(s.activity),
  );
  return health.sources.length
    ? `${health.status} · ${working.length}/${health.sources.length} sources`
    : health.status;
}

/** What is wrong, naming only the affected sources and components; `null` when healthy or unknown. */
export function degradation(health: SystemHealth | null): string | null {
  if (!health || health.status === 'healthy') {
    return null;
  }
  const sources = health.sources
    .filter((s) => s.connectivity !== 'connected' || TROUBLED_ACTIVITY.includes(s.activity))
    .map((s) => `${s.providerId} (${s.connectivity !== 'connected' ? s.connectivity : s.activity})`);
  const components = (['history', 'requests'] as const)
    .filter((name) => health.components[name] !== 'healthy')
    .map((name) => `${name} (${health.components[name]})`);
  const affected = [...sources, ...components];
  return affected.length ? `System ${health.status}: ${affected.join(', ')}` : `System ${health.status}`;
}
