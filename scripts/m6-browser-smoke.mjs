// Installs the packed @moav/client into a consumer outside the repository, bundles the browser probe against it and runs
// that in Playwright Chromium against a script-owned gateway. Vite and Playwright come from this repository; every
// bundled module must come from the consumer directory. Nothing is published.
// Usage: node scripts/m6-browser-smoke.mjs --packages <dir> --browser chromium
/* global window */
import assert from 'node:assert/strict';
import { existsSync, readFileSync, realpathSync, writeFileSync } from 'node:fs';
import { join, resolve, sep } from 'node:path';
import { clearTimeout, setTimeout } from 'node:timers';
import { parseArgs } from 'node:util';
import { chromium } from 'playwright';
import { build, preview } from 'vite';
import { installTypeScriptConsumer, openFeed } from './m6-package-probes/consumers.mjs';
import { execute, fixtures, root } from './m6-package-probes/harness.mjs';

async function bundle(consumer) {
  writeFileSync(
    join(consumer, 'index.html'),
    '<!doctype html><html lang="en"><meta charset="utf-8" /><link rel="icon" href="data:," />' +
      '<script type="module" src="/src/browser/main.ts"></script></html>\n',
  );
  const modules = new Set();
  await build({
    configFile: false,
    root: consumer,
    logLevel: 'error',
    build: { outDir: 'bundle' },
    plugins: [{ name: 'record-modules', moduleParsed: ({ id }) => void modules.add(id.split('?')[0]) }],
  });
  const files = [...modules].filter((id) => existsSync(id)).map((id) => realpathSync(id));
  for (const file of files) assert.ok(file.startsWith(consumer + sep), `bundled a file outside the consumer: ${file}`);
  const sdk = join(consumer, 'node_modules', '@moav', 'client') + sep;
  assert.ok(
    files.some((file) => file.startsWith(sdk)),
    'the bundle does not contain the installed SDK',
  );
}

async function probe(consumer, gateway) {
  const proxy = (extra) => ({ target: gateway, changeOrigin: true, ...extra });
  const server = await preview({
    configFile: false,
    root: consumer,
    logLevel: 'error',
    build: { outDir: 'bundle' },
    preview: { host: '127.0.0.1', port: 0, proxy: { '/api': proxy(), '/hubs': proxy({ ws: true }) } },
  });
  let browser;
  try {
    browser = await chromium.launch();
    const page = await browser.newPage();
    const errors = [];
    const sockets = [];
    page.on('pageerror', (error) => errors.push(error.message));
    page.on('console', (message) => message.type() === 'error' && errors.push(message.text()));
    page.on('websocket', (socket) => {
      sockets.push(new Promise((done) => socket.on('close', done)));
    });
    await page.goto(server.resolvedUrls.local[0]);
    await page.waitForFunction(() => window.moavProbe, undefined, { timeout: 45_000 });
    const { result, error } = await page.evaluate(() => window.moavProbe);
    assert.equal(error, undefined, 'browser probe failed');
    assert.ok(result.observations > 0, 'no live batch arrived');
    assert.equal(result.state, 'disposed');
    assert.ok(sockets.length, 'no WebSocket was opened');
    let timer;
    const open = new Promise((_, fail) => {
      timer = setTimeout(() => fail(new Error('A WebSocket stayed open after disposal.')), 10_000);
    });
    await Promise.race([Promise.all(sockets), open]).finally(() => clearTimeout(timer));
    assert.deepEqual(errors, [], 'browser errors');
    return result;
  } finally {
    await browser?.close();
    server.httpServer.closeAllConnections?.();
    await new Promise((done) => server.httpServer.close(done));
  }
}

async function smoke(context, packages) {
  const { step, buildGateway, withGateway } = context;
  const feed = await step('open the package feed', () => openFeed(context, packages));
  await buildGateway();
  let consumer;
  await step('install and compile the npm consumer', async () => {
    consumer = await installTypeScriptConsumer(context, feed);
  });
  await step('bundle the installed SDK', () => bundle(consumer));
  const result = await step('discover, receive a live batch and dispose', () =>
    withGateway('browser', (url) => probe(consumer, url)),
  );
  const catalog = JSON.parse(readFileSync(join(fixtures, 'catalog.json'), 'utf8'));
  assert.equal(result.revision, catalog.revision);
  assert.deepEqual(
    result.signalIds,
    catalog.signals.map((s) => s.id),
  );
  process.stdout.write(`${JSON.stringify(result)}\n`);
}

const { values } = parseArgs({ options: { packages: { type: 'string' }, browser: { type: 'string' } } });
if (!values.packages || values.browser !== 'chromium') {
  process.stderr.write('Usage: m6-browser-smoke.mjs --packages <dir> --browser chromium\n');
  process.exitCode = 2;
} else {
  const output = resolve(root, 'artifacts', 'm6', 'package-smoke', 'browser.json');
  await execute('browser smoke', output, (context) => smoke(context, values.packages));
}
