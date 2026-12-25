// Builds and starts the Compose stack under its own project name, reads through the demo origin, restarts the gateway,
// checks that history and a completed request survived, and removes everything it created.
// Usage: node scripts/compose-smoke.mjs      (needs Docker with Compose v2)
import assert from 'node:assert/strict';
import { composeProject, dockerProblem, freePorts, json, waitFor } from './compose-lib.mjs';

const problem = dockerProblem();
if (problem) {
  console.error(`compose-smoke NOT RUN: it needs a running Docker engine with Compose v2.\n${problem}`);
  process.exit(1);
}

const stack = composeProject(`moav-smoke-${process.pid}`, await freePorts());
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
