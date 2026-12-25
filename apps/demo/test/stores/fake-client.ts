// A minimal CommunicationClient double for the session and investigation store tests.
import type { CatalogManifest, ConnectionState, SystemHealth } from '@moav/client';
import { vi } from 'vitest';
import { CATALOG } from '../catalog-fixture';

export class FakeClient {
  static instances: FakeClient[] = [];
  private state: ConnectionState = 'disconnected';
  readonly listeners = new Set<(state: ConnectionState) => void>();
  readonly healthListeners: ((health: SystemHealth) => void)[] = [];
  readonly healthHandles: { state: string; end(state: 'closed' | 'faulted'): void }[] = [];
  catalog: CatalogManifest = CATALOG;

  constructor() {
    FakeClient.instances.push(this);
  }

  get connectionState(): ConnectionState {
    return this.state;
  }

  /** Changes the state and notifies asynchronously, like the SDK. */
  move(state: ConnectionState): void {
    if (state === this.state) {
      return;
    }
    this.state = state;
    for (const listener of this.listeners) {
      void Promise.resolve().then(() => {
        if (this.listeners.has(listener)) listener(state);
      });
    }
  }

  onConnectionStateChange(listener: (state: ConnectionState) => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  readonly getCatalog = vi.fn(async () => this.catalog);
  readonly connect = vi.fn(async () => this.move('connected'));
  readonly dispose = vi.fn(async () => this.move('disposed'));
  readonly subscribeHealth = vi.fn(async (callback: (health: SystemHealth) => void) => {
    let close: (info: { state: string }) => void = () => undefined;
    const handle = {
      state: 'live',
      closed: new Promise<{ state: string }>((resolve) => (close = resolve)),
      end(state: 'closed' | 'faulted') {
        handle.state = state;
        close({ state });
      },
    };
    this.healthListeners.push(callback);
    this.healthHandles.push(handle);
    return handle;
  });
}

export function lastClient(): FakeClient {
  const client = FakeClient.instances.at(-1);
  if (!client) {
    throw new Error('no client created');
  }
  return client;
}

/** Lets pending promise callbacks run. */
export async function settle(): Promise<void> {
  for (let i = 0; i < 20; i++) {
    await Promise.resolve();
  }
}
