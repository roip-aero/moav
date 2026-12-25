import type { OriginHealth, SubscriptionState } from '@moav/client';
import { defineStore } from 'pinia';
import { computed, shallowRef, watch } from 'vue';
import { latestHealth, sourceState } from '../features/sources/model';
import { formatTimestamp } from '../format';
import { useSessionStore } from './session';

export const TIMELINE_LIMIT = 100;

export type TimelineKind = 'disconnect' | 'reconnect' | 'revalidation' | 'backfill' | 'gap' | 'source' | 'request';

export interface TimelineEntry {
  readonly id: number;
  readonly at: string;
  readonly kind: TimelineKind;
  /** Display name of the source, or `null` for the client connection. */
  readonly source: string | null;
  readonly text: string;
}

/** What a subscription handle has been through, as far as the timeline has seen it. */
export interface Progress {
  recoveries: number;
  discontinuities: number;
  /** Observations delivered by the recovery that is not yet recorded. */
  recovered: number;
}

/** The members of a subscription handle the timeline reads. */
export interface RecoveringHandle {
  readonly state: SubscriptionState;
  readonly recoveries: number;
  readonly discontinuities: number;
  readonly recoveryError: Error | undefined;
  readonly ack: { readonly gatewaySessionId: string };
}

export function progressOf(handle?: RecoveringHandle): Progress {
  return { recoveries: handle?.recoveries ?? 0, discontinuities: handle?.discontinuities ?? 0, recovered: 0 };
}

/**
 * The connection timeline. It records from application start, whichever workspace is on screen: the connection and the
 * state of every source by itself, and the recovery of subscriptions as told by the workspaces that hold them.
 */
export const useTimelineStore = defineStore('timeline', () => {
  const session = useSessionStore();
  const since = new Date().toISOString();
  const entries = shallowRef<readonly TimelineEntry[]>([]);
  /** The newest state seen of each source, pushed or polled; kept while the connection is away. */
  const known = shallowRef<ReadonlyMap<string, OriginHealth>>(new Map());
  const holders: (() => number)[] = [];
  let sequence = 0;
  let wasDisconnected = false;
  let watchedAtDisconnect = false;

  function record(kind: TimelineKind, providerId: string | null, text: string): void {
    const source =
      providerId === null
        ? null
        : session.catalog?.sources.find((s) => s.providerId === providerId)?.displayName || providerId;
    const entry = { id: ++sequence, at: new Date().toISOString(), kind, source, text };
    entries.value = [entry, ...entries.value].slice(0, TIMELINE_LIMIT);
  }

  /** A workspace that subscribes tells how many subscriptions it holds. */
  function holding(count: () => number): void {
    holders.push(count);
  }

  /** A pushed state always applies; a polled one only when it is newer than what is known. */
  function learn(sources: readonly OriginHealth[], pushed: boolean): void {
    const next = new Map(known.value);
    for (const source of sources) {
      const newest = pushed ? source : latestHealth(next.get(source.providerId), source);
      if (newest) next.set(source.providerId, newest);
    }
    known.value = next;
  }

  /** Records what a handle went through since the last look. `subject` names the stream, if it is one of several. */
  function inspect(
    providerId: string,
    handle: RecoveringHandle,
    seen: Progress,
    backfill: boolean,
    subject?: string,
  ): void {
    const about = subject ? `${subject}: ` : '';
    if (handle.discontinuities > seen.discontinuities) {
      seen.discontinuities = handle.discontinuities;
      record('gap', providerId, `${about}Gap: a live batch was lost`);
    }
    if (handle.recoveries > seen.recoveries && handle.state === 'live') {
      seen.recoveries = handle.recoveries;
      record('revalidation', providerId, `${about}Handle revalidated (gateway session ${handle.ack.gatewaySessionId})`);
      if (handle.recoveryError) {
        record('gap', providerId, `${about}Gap: backfill incomplete, ${handle.recoveryError.message}`);
      } else if (backfill) {
        record('backfill', providerId, `${about}Backfill complete: ${seen.recovered} recovered observations`);
      } else {
        record('gap', providerId, `${about}Gap: observations during the outage were not backfilled (no history)`);
      }
      seen.recovered = 0;
    }
  }

  /** A workspace releases its subscriptions while the connection is away: their recovery will not be seen. */
  function abandoned(workspace: string): void {
    record('gap', null, `Gap: ${workspace} was left during an outage, so recovery of its streams was not checked`);
  }

  watch(
    () => session.connectionState,
    (state, previous) => {
      if (previous === 'connected' && state !== 'connected') {
        wasDisconnected = true;
        watchedAtDisconnect = holders.some((count) => count() > 0);
        record('disconnect', null, `Client connection ${state === 'reconnecting' ? 'lost, reconnecting' : state}`);
      } else if (state === 'connected' && wasDisconnected) {
        wasDisconnected = false;
        const unchecked = watchedAtDisconnect
          ? ''
          : '. No stream was subscribed when it was lost, so missed observations were not checked';
        record('reconnect', null, `Client connection restored${unchecked}`);
      }
    },
    { flush: 'sync' },
  );

  watch(
    () => session.health,
    (health) => {
      if (health) learn(health.sources, true);
    },
    { immediate: true },
  );

  const healthBySource = computed(
    () => new Map((session.catalog?.sources ?? []).map((s) => [s.providerId, known.value.get(s.providerId)])),
  );

  // A state transition of a source, recorded on that source only.
  watch(healthBySource, (next, previous) => {
    for (const [providerId, health] of next) {
      const before = previous.get(providerId);
      if (!before || !health) continue;
      const from = sourceState(before);
      const to = sourceState(health);
      if (from.kind === to.kind) continue;
      record('source', providerId, `${from.label} → ${to.label}`);
      if (from.kind === 'interrupted' || from.kind === 'silent') {
        const interval = `${formatTimestamp(before.changedAt)} to ${formatTimestamp(health.changedAt)}`;
        record('gap', providerId, `Gap: no observations from ${interval}`);
      }
    }
  });

  return { since, entries, healthBySource, record, holding, learn, inspect, abandoned };
});
