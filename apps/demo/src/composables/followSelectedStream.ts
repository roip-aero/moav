import type { StreamKey } from '@moav/client';
import { onScopeDispose, watch } from 'vue';

/** What the follower needs from the store. */
export interface StreamFollowerStore {
  readonly selectedStream: StreamKey | null;
  watchStream(key: StreamKey | null): void;
}

/**
 * Makes the calling component (or effect scope) own the live subscription: it follows the selected stream and releases
 * it when the scope ends (component unmount).
 */
export function followSelectedStream(store: StreamFollowerStore): void {
  watch(
    () => store.selectedStream,
    (key) => store.watchStream(key),
    { immediate: true },
  );
  onScopeDispose(() => store.watchStream(null));
}
