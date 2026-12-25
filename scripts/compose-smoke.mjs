// Builds and starts the Compose stack under its own project name, reads through the demo origin, restarts the gateway,
// checks that history and a completed request survived, and removes everything it created.
// Usage: node scripts/compose-smoke.mjs                 runs the smoke test (needs Docker with Compose v2)
//        node scripts/compose-smoke.mjs --self-test     checks its BFF rule and the CI jobs that run it, without Docker
/* global URL */
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { composeProject, dockerProblem, freePorts, json, waitFor } from './compose-lib.mjs';

/**
 * Waits until the BFF reports its gateway as connected. Its liveness and even its readiness answer 200 with a wrong
 * gateway address, so only the body proves the connection.
 */
function bffReachesGateway(url, timeoutMs) {
  return waitFor(
    'The BFF connection to its gateway',
    async () => {
      const health = await json(`${url}/health/ready`);
      const state = health.upstream.find((upstream) => upstream.gateway === 'primary')?.state;
      if (state !== 'connected') throw new Error(`primary is ${state ?? 'not listed'}`);
      return true;
    },
    timeoutMs,
  );
}

async function selfTest() {
  let upstream = [];
  const bff = createServer((request, response) => response.end(JSON.stringify({ status: 'Healthy', upstream })));
  await new Promise((resolve) => bff.listen(0, '127.0.0.1', resolve));
  const url = `http://127.0.0.1:${bff.address().port}`;
  try {
    for (const wrong of [
      [],
      [{ gateway: 'primary', state: 'unavailable' }],
      [{ gateway: 'primary', state: 'reconnecting' }],
      [{ gateway: 'other', state: 'connected' }],
    ]) {
      upstream = wrong;
      await assert.rejects(bffReachesGateway(url, 100), /did not happen/, JSON.stringify(wrong));
    }
    upstream = [{ gateway: 'primary', state: 'connected' }];
    assert.equal(await bffReachesGateway(url, 5_000), true);
  } finally {
    bff.close();
  }

  const workflow = (name) =>
    readFileSync(new URL(`../.github/workflows/${name}`, import.meta.url), 'utf8').replaceAll('\r\n', '\n');
  /** The text of one job: from its key to the next key at the same depth. */
  const job = (text, name) => text.split(`\n  ${name}:\n`)[1]?.split(/\n {2}[\w-]+:\n/)[0] ?? '';

  // The served demo's browser suite needs the packages and the browser first.
  const compose = job(workflow('ci.yml'), 'compose');
  const order = [
    'run: node scripts/compose-smoke.mjs --self-test',
    'run: node scripts/compose-smoke.mjs\n',
    'run: npm ci\n',
    'run: npx playwright install --with-deps msedge',
    'run: npx playwright test --config deploy/e2e/playwright.config.ts',
  ].map((step) => ({ step, at: `${compose}\n`.indexOf(step) }));
  for (const [i, { step, at }] of order.entries()) {
    assert.ok(at >= 0, `ci.yml, job compose: no "${step.trim()}"`);
    assert.ok(i < 2 || at > order[i - 1].at, `ci.yml, job compose: "${step.trim()}" comes too early`);
  }

  for (const name of ['two-hour', 'eight-hour']) {
    assert.match(
      job(workflow('endurance.yml'), name),
      /--duration \d\d:00:00 --release /,
      `endurance.yml, job ${name}: not a --release run`,
    );
  }
  console.log('compose-smoke self-test passed.');
}

if (process.argv.includes('--self-test')) {
  await selfTest();
  process.exit(0);
}

const problem = dockerProblem();
if (problem) {
  console.error(`compose-smoke NOT RUN: it needs a running Docker engine with Compose v2.\n${problem}`);
  process.exit(1);
}

const ports = await freePorts();
const stack = composeProject(`moav-smoke-${process.pid}`, ports);
const api = `${stack.demoUrl}/api/v1`;

let removing;
const remove = () => (removing ??= stack.down());
for (const signal of ['SIGINT', 'SIGTERM']) {
  process.once(signal, () => void remove().finally(() => process.exit(1)));
}

async function step(name, action) {
  const started = Date.now();
  const result = await action();
  console.log(`ok  ${name} (${Math.round((Date.now() - started) / 1000)} s)`);
  return result;
}

/** The observation references of one stream in a fixed receipt interval. */
async function recorded(stream, from, to) {
  const result = await json(`${api}/history/signals/query`, {
    streams: [stream],
    from,
    to,
    timeBasis: 'received',
    limit: 1000,
  });
  // The outer list has one entry per requested stream.
  return result.items[0].items.map((item) => item.observation.observationRef);
}

const requestStatus = async (id) => (await json(`${api}/requests/${id}`)).status;

try {
  await step('build and start gateway and demo', () => stack.up());

  const stream = await step('read the catalog through the demo origin', async () => {
    const catalog = await waitFor('The catalog', () => json(`${api}/catalog`));
    assert.ok(catalog.signals.length > 0, 'the catalog declares no signals');
    const signal = catalog.signals.find((s) => s.providerId === 'demo.uav-a' && s.id === 'a.level');
    assert.ok(signal, 'a.level is not in the catalog');
    const entity = catalog.entities.find((e) => e.providerId === signal.providerId);
    return { providerId: signal.providerId, entityId: entity.id, signalId: signal.id };
  });

  const from = new Date(Date.now() - 60_000).toISOString();
  await step('read a live value through the demo origin', () =>
    waitFor('A live value', async () => {
      const current = await json(`${api}/current/signals/query`, { streams: [stream] });
      return current.items[0]?.latest?.value ?? undefined;
    }),
  );

  const requestId = await step('complete a request', async () => {
    const accepted = await json(`${api}/requests`, {
      providerId: 'demo.uav-a',
      operationId: 'a.run-steps',
      operationVersion: 1,
      idempotencyKey: `compose-smoke-${process.pid}`,
      input: { steps: 2, stepMs: 50 },
    });
    await waitFor('A succeeded request', async () =>
      (await requestStatus(accepted.requestId)) === 'succeeded' ? true : undefined,
    );
    return accepted.requestId;
  });

  const to = new Date(Date.now() + 1_000).toISOString();
  const before = await step('record history', () =>
    waitFor('Recorded history', async () => {
      const refs = await recorded(stream, from, to);
      return refs.length > 0 ? refs : undefined;
    }),
  );

  await step('keep the databases in two volumes, as a non-root user', async () => {
    const files = await stack.run(['exec', '-T', 'gateway', 'ls', '/data/history', '/data/requests']);
    assert.match(files, /history\.sqlite/);
    assert.match(files, /requests\.db/);
    for (const service of ['gateway', 'demo']) {
      const uid = (await stack.run(['exec', '-T', service, 'id', '-u'])).trim();
      assert.notEqual(uid, '0', `${service} runs as root`);
    }
  });

  await step('publish on loopback only', async () => {
    for (const service of ['gateway', 'demo']) {
      assert.match((await stack.run(['port', service, '8080'])).trim(), /^127\.0\.0\.1:\d+$/);
    }
  });

  await step('ship no repository state, host modules or databases', async () => {
    for (const [service, directory] of [
      ['gateway', '/app'],
      ['demo', '/usr/share/nginx/html'],
    ]) {
      const found = await stack.run([
        'exec',
        '-T',
        service,
        'sh',
        '-c',
        `find ${directory} -name .git -o -name .agents -o -name node_modules -o -name '*.db' -o -name '*.sqlite*'`,
      ]);
      assert.equal(found.trim(), '', `${service} contains ${found}`);
    }
  });

  await step('restart the gateway', async () => {
    const session = (await json(`${api}/system/info`)).gatewaySessionId;
    await stack.run(['restart', 'gateway']);
    await waitFor('A new gateway session', async () =>
      (await json(`${api}/system/info`)).gatewaySessionId === session ? undefined : true,
    );
    await stack.up();
  });

  await step('keep history and the completed request', async () => {
    assert.equal(await waitFor('The request', () => requestStatus(requestId)), 'succeeded');
    const after = await waitFor('History after the restart', () => recorded(stream, from, to));
    // Rows still queued at the first read may have been flushed on shutdown, so more is allowed, less is not.
    const kept = new Set(after);
    const lost = before.filter((ref) => !kept.has(ref));
    assert.deepEqual(lost, [], 'observations recorded before the restart are gone');
  });

  await step('start the bff and benchmark profiles', () => stack.up(['bff', 'benchmark']));
  await step('connect the bff to the gateway', () =>
    bffReachesGateway(`http://127.0.0.1:${ports.MOAV_BFF_PORT}`, 120_000),
  );

  console.log('compose-smoke passed.');
} catch (error) {
  console.error(`compose-smoke FAILED: ${error.message}`);
  console.error(await stack.run(['--profile', '*', 'logs', '--tail', '80']).catch((e) => e.message));
  process.exitCode = 1;
} finally {
  await remove().catch((error) => {
    console.error(`Cleanup failed; remove the project ${stack.name} by hand. ${error.message}`);
    process.exitCode = 1;
  });
}
