import type { StartOptions } from './stores/session';

/** What the page lifecycle needs from the store. */
export interface LifecycleStore {
  stop(): Promise<void>;
  resume(options: StartOptions): Promise<void>;
}

/** The window events used here (a structural subset of `Window`, so tests can pass an `EventTarget`). */
export interface LifecycleTarget {
  addEventListener(type: 'pagehide' | 'pageshow', listener: (event: Event) => void): void;
}

/**
 * Releases the subscription and disposes the client when the page is hidden (`pagehide`), and starts both again when
 * the browser restores the page from its back/forward cache (`pageshow` with `persisted`). The restart waits for the
 * pending teardown.
 */
export function installPageLifecycle(target: LifecycleTarget, store: LifecycleStore, options: StartOptions): void {
  target.addEventListener('pagehide', () => {
    void store.stop();
  });
  target.addEventListener('pageshow', (event) => {
    if ((event as PageTransitionEvent).persisted) {
      void store.resume(options);
    }
  });
}
