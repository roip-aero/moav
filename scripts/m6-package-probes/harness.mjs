// One run of a package probe: an owned directory outside the repository, tracked child processes and gateways, named
// steps, and a cleanup that fails on leftovers. The summary is written on success and on failure.
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, dirname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath, URL } from 'node:url';
import { startGateway } from '../m6-example-host.mjs';
import { findLeaks, killTree, listProcesses, runProcess } from './process.mjs';

export const root = fileURLToPath(new URL('../..', import.meta.url));
export const probes = join(root, 'scripts', 'm6-package-probes');
export const fixtures = join(root, 'contracts', 'fixtures', 'm6-examples');

// Build servers would outlive the run and hold files in the owned directory.
export const baseEnv = {
  ...process.env,
  DOTNET_NOLOGO: '1',
  DOTNET_CLI_TELEMETRY_OPTOUT: '1',
  DOTNET_CLI_USE_MSBUILD_SERVER: '0',
  MSBUILDDISABLENODEREUSE: '1',
  UseSharedCompilation: 'false',
};

const remove = (path) => rmSync(path, { recursive: true, force: true, maxRetries: 20, retryDelay: 250 });

/** Runs `action` with a fresh context, cleans up and sets the exit code. */
export async function execute(label, summaryPath, action) {
  const since = Date.now();
  const spawned = new Set();
  const gateways = new Set();
  const summary = { probe: label, passed: false, startedAt: new Date(since).toISOString(), steps: [] };
  let work;

  const run = (name, command, args, { cwd = root, env = baseEnv, timeoutMs = 600_000 } = {}) =>
    runProcess(name, command, args, { cwd, env, timeoutMs, spawned });

  // Progress goes to stderr, so that stdout stays machine readable.
  async function step(name, body) {
    const started = Date.now();
    process.stderr.write(`[m6] ${name}\n`);
    try {
      const detail = await body();
      summary.steps.push({ name, status: 'passed', durationMs: Date.now() - started, ...(detail ? { detail } : {}) });
      return detail;
    } catch (error) {
      summary.steps.push({ name, status: 'failed', durationMs: Date.now() - started, error: error.message });
      throw error;
    }
  }

  const buildGateway = () =>
    step('build gateway', async () => {
      await run('build-gateway', 'dotnet', ['build', 'src/Moav.Gateway/Moav.Gateway.csproj', '-c', 'Release']);
    });

  /** Runs `body` against a fresh gateway with its own storage, and always stops it. */
  async function withGateway(name, body) {
    const gateway = await startGateway({ dir: join(work, 'gateways', name), spawned });
    gateways.add(gateway);
    try {
      return await body(gateway.url);
    } finally {
      await gateway.stop();
      gateways.delete(gateway);
    }
  }

  /** Stops everything this run started, fails on leftovers and removes the owned directory. */
  async function cleanup() {
    for (const gateway of gateways) await gateway.stop();
    if (!work) return;
    try {
      await step('no leaked processes', async () => {
        const { processes, listerPid } = await listProcesses();
        const leaks = findLeaks(processes, { spawned, since, marker: basename(work), ignore: [listerPid] });
        for (const leak of leaks) killTree(leak.pid);
        const names = leaks.map((leak) => `${leak.pid} ${leak.name} ${leak.command}`);
        assert.deepEqual(names, [], 'processes outlived the run');
      });
    } finally {
      await step('remove temporary files', () => remove(work));
    }
  }

  function interrupted() {
    spawned.forEach(killTree);
    if (work) remove(work);
    process.exit(1);
  }
  for (const signal of ['SIGINT', 'SIGTERM']) process.once(signal, interrupted);

  let failure;
  try {
    assert.ok(process.version.startsWith('v24.'), `The probe needs Node 24; this is ${process.version}.`);
    work = realpathSync(mkdtempSync(join(tmpdir(), 'moav-m6-')));
    const fromRoot = relative(realpathSync(root), work);
    assert.ok(
      fromRoot.startsWith(`..${sep}`) || resolve(fromRoot) === fromRoot,
      'The work directory is inside the repo.',
    );
    await action({ work, summary, run, step, buildGateway, withGateway });
  } catch (error) {
    failure = error;
  }
  try {
    await cleanup();
  } catch (error) {
    failure ??= error;
  }
  summary.passed = !failure;
  summary.finishedAt = new Date().toISOString();
  if (summaryPath) {
    mkdirSync(dirname(summaryPath), { recursive: true });
    writeFileSync(summaryPath, `${JSON.stringify(summary, null, 2)}\n`);
  }
  if (failure) {
    process.stderr.write(`M6 ${label} failed: ${failure.message}\n`);
    process.exitCode = 1;
  } else {
    process.stderr.write(`M6 ${label} passed.${summaryPath ? ` Summary: ${summaryPath}` : ''}\n`);
  }
}
