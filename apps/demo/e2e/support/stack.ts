// The stack every browser test runs against: real gateway ← TCP proxy ← application server ← browser.
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test as base, expect } from '@playwright/test';
import type { Page } from '@playwright/test';
import { startAppServer, startGateway } from './processes';
import type { Gateway, GatewayOptions, OwnedProcess } from './processes';
import { startTcpProxy } from './proxy';
import type { TcpProxy } from './proxy';

export { expect };

export interface StackOptions extends GatewayOptions {
  /** Writes files the gateway needs (for example a catalog) into the temporary directory before it starts. */
  readonly prepare?: (directory: string) => Promise<GatewayOptions>;
}

export interface Stack {
  /** Temporary directory holding the gateway's databases; removed by `dispose()`. */
  readonly directory: string;
  readonly gateway: Gateway;
  readonly proxy: TcpProxy;
  readonly app: OwnedProcess;
  /** Stops every process and removes the temporary directory. */
  dispose(): Promise<void>;
}

export async function createStack(options: StackOptions = {}): Promise<Stack> {
  const directory = await mkdtemp(path.join(tmpdir(), 'moav-e2e-'));
  const cleanups: (() => Promise<void>)[] = [
    // A killed process may hold its database files for a moment.
    () => rm(directory, { recursive: true, force: true, maxRetries: 40, retryDelay: 250 }),
  ];
  const dispose = async (): Promise<void> => {
    while (cleanups.length) {
      await cleanups.pop()?.();
    }
  };
  try {
    const prepared = await options.prepare?.(directory);
    const gateway = await startGateway(directory, { ...options, ...prepared });
    cleanups.push(() => gateway.stop());
    const proxy = await startTcpProxy(gateway.port);
    cleanups.push(() => proxy.stop());
    const app = await startAppServer(proxy.url);
    cleanups.push(() => app.stop());
    return { directory, gateway, proxy, app, dispose };
  } catch (error) {
    await dispose();
    throw error;
  }
}

/** `launch()` starts a stack that is disposed after the test, whatever its outcome. */
export const test = base.extend<{ launch: (options?: StackOptions) => Promise<Stack> }>({
  // Playwright requires the destructuring pattern even when a fixture needs no other fixture.
  // eslint-disable-next-line no-empty-pattern
  launch: async ({}, use) => {
    const stacks: Stack[] = [];
    await use(async (options) => {
      const stack = await createStack(options);
      stacks.push(stack);
      return stack;
    });
    for (const stack of stacks) {
      await stack.dispose();
    }
  },
});

/** Waits until the app bar reports the connection as `connected`. */
export async function expectConnected(page: Page): Promise<void> {
  await expect(page.getByTestId('connection-state')).toHaveText('connected', { timeout: 60_000 });
}
