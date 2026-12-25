// The stack harness itself: what the workspace specs rely on.
import { access, readdir } from 'node:fs/promises';
import { createStack, expect, expectConnected, test } from './support/stack';

async function json<T>(url: string): Promise<T> {
  const response = await fetch(url, { signal: AbortSignal.timeout(10_000) });
  expect(response.status, url).toBe(200);
  return (await response.json()) as T;
}

interface SystemInfo {
  readonly adapterInstanceId: string;
  readonly gatewaySessionId: string;
}

test('runs the combined adapter with temporary history, restarts on the same port and reconnects', async ({
  page,
  launch,
}) => {
  const stack = await launch();
  const before = await json<SystemInfo>(`${stack.proxy.url}/api/v1/system/info`);
  expect(before.adapterInstanceId).toBe('demo.combined');
  await json(`${stack.proxy.url}/api/v1/history/availability`);
  expect(await readdir(stack.directory)).toEqual(expect.arrayContaining(['history.sqlite', 'requests.db']));
  await page.goto(stack.app.url);
  await expectConnected(page);

  const { url } = stack.gateway;
  await stack.gateway.restart();
  expect(stack.gateway.url).toBe(url);
  const after = await json<SystemInfo>(`${stack.proxy.url}/api/v1/system/info`);
  expect(after.gatewaySessionId).not.toBe(before.gatewaySessionId);
  await expectConnected(page);
});

test('cuts and restores the client connection and removes everything when disposed', async () => {
  const stack = await createStack({ providerType: 'GroundStation' });
  try {
    const info = `${stack.proxy.url}/api/v1/system/info`;
    await json(info);
    stack.proxy.cut();
    await expect(json(info)).rejects.toThrow();
    // The gateway itself keeps running.
    await json(`${stack.gateway.url}/api/v1/system/info`);
    stack.proxy.restore();
    await json(info);
  } finally {
    await stack.dispose();
  }
  await expect(access(stack.directory)).rejects.toThrow();
  for (const url of [stack.gateway.url, stack.proxy.url, stack.app.url]) {
    await expect(fetch(url, { signal: AbortSignal.timeout(5_000) }), url).rejects.toThrow();
  }
});
