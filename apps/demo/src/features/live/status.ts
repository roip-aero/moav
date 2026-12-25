// How the state of a live stream is worded, coloured and announced.
import type { StatusTone } from '../../tokens';
import type { StreamStatus } from './store';

export const STATUS_LOOKS: Readonly<Record<StreamStatus, { readonly label: string; readonly tone: StatusTone }>> = {
  waitingForConnection: { label: 'waiting for connection', tone: 'neutral' },
  waitingForCatalog: { label: 'waiting for catalog', tone: 'neutral' },
  subscribing: { label: 'subscribing', tone: 'info' },
  initializing: { label: 'initializing', tone: 'info' },
  live: { label: 'live', tone: 'success' },
  recovering: { label: 'recovering', tone: 'warning' },
  interrupted: { label: 'interrupted', tone: 'warning' },
  closed: { label: 'closed', tone: 'neutral' },
  failed: { label: 'failed', tone: 'error' },
};

/** What an interruption means for what is on screen, or `null` when every stream is delivered. */
export function interruptionText(statuses: readonly StreamStatus[]): string | null {
  const affected = statuses.filter((s) => s === 'interrupted' || s === 'recovering').length;
  if (!affected) return null;
  const which = affected === statuses.length ? 'every selected stream' : `${affected} of ${statuses.length} streams`;
  return `Delivery is interrupted for ${which}. The last values stay visible, and delivery resumes by itself.`;
}

/** One sentence for screen readers. It changes with the states only, not with the values. */
export function statusSummary(streams: readonly { readonly name: string; readonly status: StreamStatus }[]): string {
  const names = new Map<StreamStatus, string[]>();
  for (const { name, status } of streams) {
    names.set(status, [...(names.get(status) ?? []), name]);
  }
  return [...names].map(([status, list]) => `${list.join(', ')}: ${STATUS_LOOKS[status].label}.`).join(' ');
}
