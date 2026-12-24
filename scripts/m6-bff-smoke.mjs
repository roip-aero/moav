// Starts an isolated gateway and reference BFF, verifies two downstream consumers and local reads through a gateway
// outage, and terminates everything it started, also on failure.
// Usage: node scripts/m6-bff-smoke.mjs [--output artifacts/m6/bff-results.json]
/* global fetch, AbortController, AbortSignal, TextDecoderStream */
import assert from 'node:assert/strict';
import { existsSync, mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { parseArgs } from 'node:util';
import { baseEnv, execute, root } from './m6-package-probes/harness.mjs';
import { killTree, start } from './m6-package-probes/process.mjs';

const project = 'examples/Moav.Examples.Bff/Moav.Examples.Bff.csproj';
const assembly = join(root, 'examples/Moav.Examples.Bff/bin/Release/net10.0/Moav.Examples.Bff.dll');
const timeoutMs = 60_000;

const { values } = parseArgs({ options: { output: { type: 'string' } } });

await execute('bff-smoke', values.output && resolve(values.output), async (context) => {
  const { work, run, step, buildGateway, withGateway } = context;
  await buildGateway();
  await step('build BFF', async () => {
    await run('build-bff', 'dotnet', ['build', project, '-c', 'Release']);
  });

  let bff;
  try {
    await withGateway('bff', async (gatewayUrl) => {
      bff = await step('start BFF', () => startBff(join(work, 'bff'), gatewayUrl, context));
      await step('connect to the gateway', () => upstream(bff.url, 'live'));
      await step('two consumers', () => twoConsumers(bff.url));
      await step('background records', () => collected(bff.url));
    });
    await step('local reads without the gateway', async () => {
      await upstream(bff.url, 'stale');
      const records = await get(bff.url, '/api/records?gateway=primary&limit=10');
      assert.ok(records.length > 0, 'no local records');
    });
  } finally {
    await bff?.stop();
  }
});

/** The BFF with its own working directory and database, on a port it chooses. */
async function startBff(dir, gatewayUrl, { step }) {
  assert.ok(existsSync(assembly), `${assembly} does not exist.`);
  mkdirSync(dir, { recursive: true });
  const inherited = /^(ASPNETCORE_|DOTNET_URLS|URLS$|Bff__|Logging__|OTEL_)/i;
  const env = Object.fromEntries(Object.entries(baseEnv).filter(([name]) => !inherited.test(name)));
  const { child, output } = start(
    'dotnet',
    [
      assembly,
      '--urls=http://127.0.0.1:0',
      '--Bff:Gateways:0:Name=primary',
      `--Bff:Gateways:0:BaseAddress=${gatewayUrl}/`,
      `--Bff:DatabasePath=${join(dir, 'records.db')}`,
      '--Bff:CollectIntervalMs=200',
    ],
    { cwd: dir, env },
  );
  let exited = false;
  const closed = new Promise((done) => {
    child.once('close', done);
    child.once('error', done);
  }).then(() => (exited = true));
  // The harness exits directly when interrupted; the BFF must not outlive it.
  process.once('exit', () => {
    if (!exited) killTree(child.pid);
  });
  const stop = () =>
    step('stop BFF', async () => {
      if (!exited) killTree(child.pid);
      await Promise.race([closed, delay(10_000, undefined, { ref: false })]);
      assert.ok(exited, 'The BFF did not stop.');
    });

  try {
    const url = await until('the BFF to listen', () => {
      assert.ok(!exited, `The BFF exited.\n${output.stdout.slice(-3000)}${output.stderr.slice(-3000)}`);
      // The trailing whitespace keeps a partly received line from matching.
      return /Now listening on: (http:\/\/\S+)\s/.exec(output.stdout)?.[1];
    });
    return { url, stop };
  } catch (error) {
    await stop();
    throw error;
  }
}

async function twoConsumers(url) {
  const streams = (await get(url, '/api/gateways/primary/streams')).filter((s) =>
    ['int32', 'float64'].includes(s.kind),
  );
  assert.ok(streams.length >= 2, 'the catalog offers fewer than two numeric streams');
  const chosen = streams.slice(0, 2);
  const query = (list) => list.map((s) => `stream=${s.stream}`).join('&');

  const open = [];
  try {
    const first = await consumer(url, query(chosen));
    open.push(first);
    const second = await consumer(url, query([...chosen].reverse()));
    open.push(second);
    for (const { next } of open) {
      const reading = await next();
      const stream = chosen.find((s) => s.stream === reading.stream);
      assert.ok(stream, 'a reading of a stream that was not selected');
      assert.equal(reading.unit, stream.unit);
      assert.equal(typeof reading.value, 'number');
      assert.ok(reading.sourceTime, 'no source time');
    }

    first.close();
    const seen = Date.parse((await second.next()).receivedTime);
    await until('readings after the other consumer left', async () => {
      return Date.parse((await second.next()).receivedTime) > seen + 1000;
    });
  } finally {
    for (const { close } of open) close();
  }
}

/** One server-sent event consumer; `next` resolves to the next reading. */
async function consumer(url, query) {
  const abort = new AbortController();
  const signal = AbortSignal.any([abort.signal, AbortSignal.timeout(timeoutMs)]);
  const response = await fetch(`${url}/api/gateways/primary/live?${query}`, { signal });
  assert.equal(response.status, 200);
  const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
  const readings = [];
  let buffer = '';

  async function next() {
    while (readings.length === 0) {
      const { done, value } = await reader.read();
      assert.ok(!done, 'the event stream ended');
      const events = (buffer + value.replaceAll('\r', '')).split('\n\n');
      buffer = events.pop();
      for (const event of events) {
        const lines = event.split('\n');
        if (!lines.includes('event: readings')) continue;
        const data = lines.filter((line) => line.startsWith('data:')).map((line) => line.slice(5));
        readings.push(...JSON.parse(data.join('\n')).readings);
      }
    }
    return readings.shift();
  }

  return { next, close: () => abort.abort() };
}

async function collected(url) {
  return until('local records', async () => {
    const [collection] = await get(url, '/api/collection');
    if (collection.recordCount === 0 || collection.coverage === 'pending') return false;
    assert.equal(collection.coverage, 'complete');
    return { records: collection.recordCount };
  });
}

function upstream(url, state) {
  return until(`the upstream to be ${state}`, async () => {
    const [status] = await get(url, '/api/status');
    return status.state === state;
  });
}

async function get(url, path) {
  const response = await fetch(`${url}${path}`, { signal: AbortSignal.timeout(10_000) });
  assert.equal(response.status, 200, `GET ${path} answered ${response.status}`);
  return response.json();
}

/** Polls until `probe` returns something truthy, and returns it. */
async function until(what, probe) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const result = await probe();
    if (result) return result;
    await delay(100);
  }
  throw new Error(`Timed out waiting for ${what}.`);
}
