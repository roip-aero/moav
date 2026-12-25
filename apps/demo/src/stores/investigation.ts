import { streamKeyToString } from '@moav/client';
import type { CatalogManifest, StreamKey } from '@moav/client';
import { defineStore } from 'pinia';
import { ref, shallowRef } from 'vue';
import { requiresEntity } from '../catalog';
import { useSessionStore } from './session';

/** Half-open time interval `[from, to)` as ISO 8601 UTC timestamps. */
export interface TimeInterval {
  readonly from: string;
  readonly to: string;
  /** Which timestamp of an observation the interval is in; left out when the producer does not say. */
  readonly timeBasis?: 'source' | 'received';
}

/** What one workspace hands to another. Members left out are not changed. */
export interface InvestigationContext {
  readonly streams?: readonly StreamKey[];
  readonly interval?: TimeInterval | null;
  readonly observationRef?: string | null;
}

/** Whether the catalog still declares exactly this signal stream (signal, entity scope and entity). */
function declares(catalog: CatalogManifest, key: StreamKey): boolean {
  const signal = catalog.signals.find((s) => s.providerId === key.providerId && s.id === key.signalId);
  if (!signal) {
    return false;
  }
  const entityId = key.entityId ?? null;
  if (!requiresEntity(catalog, signal)) {
    return entityId === null;
  }
  return catalog.entities.some((e) => e.providerId === key.providerId && e.id === entityId);
}

/**
 * The context shared between workspaces: selected streams, time interval, parent observation and the workspace that
 * should show them. Streams that a new catalog revision no longer declares are dropped (simulation.md, "Composition
 * rules" 6).
 */
export const useInvestigationStore = defineStore('investigation', () => {
  const session = useSessionStore();
  const streams = shallowRef<readonly StreamKey[]>([]);
  const interval = shallowRef<TimeInterval | null>(null);
  const observationRef = ref<string | null>(null);
  const targetWorkspaceId = ref<string | null>(null);
  /** Changes on every `open`, so asking for the same workspace twice still navigates. */
  const openRequests = ref(0);

  /** Throws `RangeError`, without changing anything, unless `from` is before `to`. */
  function set(context: InvestigationContext): void {
    const next = context.interval;
    if (next && !(Date.parse(next.from) < Date.parse(next.to))) {
      throw new RangeError('The interval [from, to) needs two timestamps with from before to.');
    }
    if (context.streams !== undefined) {
      streams.value = [...new Map(context.streams.map((key) => [streamKeyToString(key), key])).values()];
    }
    if (next !== undefined) {
      interval.value = next;
    }
    if (context.observationRef !== undefined) {
      observationRef.value = context.observationRef;
    }
  }

  /** Sets the context, if given, and asks the shell to show the workspace. */
  function open(workspaceId: string, context: InvestigationContext = {}): void {
    set(context);
    targetWorkspaceId.value = workspaceId;
    openRequests.value++;
  }

  function clear(): void {
    streams.value = [];
    interval.value = null;
    observationRef.value = null;
    targetWorkspaceId.value = null;
  }

  function prune(catalog: CatalogManifest): void {
    const kept = streams.value.filter((key) => declares(catalog, key));
    if (kept.length !== streams.value.length) {
      streams.value = kept;
    }
  }

  session.extend({ onCatalog: prune });

  return { streams, interval, observationRef, targetWorkspaceId, openRequests, set, open, clear, prune };
});
