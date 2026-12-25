import type { SystemHealth } from '@moav/client';
import { sourceState } from '../features/sources/model';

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

/**
 * What is wrong, naming only the affected sources and components; `null` when healthy or unknown. A source is named by
 * its display name and the state its card shows.
 */
export function degradation(
  health: SystemHealth | null,
  catalogSources: readonly { readonly providerId: string; readonly displayName?: string }[] = [],
): string | null {
  if (!health || health.status === 'healthy') {
    return null;
  }
  const names = new Map(catalogSources.map((s) => [s.providerId, s.displayName]));
  const sources = health.sources
    .filter((s) => s.connectivity !== 'connected' || TROUBLED_ACTIVITY.includes(s.activity))
    .map((s) => `${names.get(s.providerId) || s.providerId} (${sourceState(s).label.toLowerCase()})`);
  const components = (['history', 'requests'] as const)
    .filter((name) => health.components[name] !== 'healthy')
    .map((name) => `${name} (${health.components[name]})`);
  const affected = [...sources, ...components];
  return affected.length ? `System ${health.status}: ${affected.join(', ')}` : `System ${health.status}`;
}
