// Installs packed artifacts into consumers outside the repository and runs those against a script-owned gateway.
// Nothing is published. Pack first (node scripts/pack-m6.mjs --output <dir>). Needs `npm ci` in the repository (for
// Vite and Playwright) and a Playwright Chromium (`npx playwright install chromium`).
// Usage: node scripts/m6-package-smoke.mjs --packages <dir> --suite all|isolation-negative [--output <file>]
// Set MOAV_NODE20 to a Node 20 executable to also run the TypeScript example with it.
import assert from 'node:assert/strict';
import { cpSync, existsSync, readFileSync, rmSync } from 'node:fs';
import { basename, dirname, join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { differences, expectedFrom, normalize } from './m6-package-probes/compare.mjs';
import {
  copyDotnetConsumers,
  copyTypeScriptConsumer,
  installTypeScriptConsumer,
  npmInstall,
  nugetConfig,
  openFeed,
} from './m6-package-probes/consumers.mjs';
import { artifactNames } from './m6-package-probes/feed.mjs';
import { baseEnv, execute, fixtures, probes, root } from './m6-package-probes/harness.mjs';
import { verifyNuGet } from './m6-package-probes/origins.mjs';

const SLOTS = 5;

const restoreEnv = (packages) => ({ ...baseEnv, NUGET_PACKAGES: packages });
const assembly = (project, name) => join(dirname(project), 'bin', 'Release', 'net10.0', `${name}.dll`);

async function all(context, packages) {
  const { work, summary, run, step, buildGateway, withGateway } = context;
  const feed = await step('open the package feed', () => openFeed(context, packages));
  const { version } = feed;

  await buildGateway();

  const projects = copyDotnetConsumers(context, feed);
  await step('restore and build .NET consumers', async () => {
    const cache = join(work, 'nuget-cache');
    const resolved = {};
    for (const [project, required] of [
      [projects.console, ['Moav.Client', 'Moav.Contracts']],
      [projects.provider, ['Moav.Contracts', 'Moav.Provider.Abstractions', 'Moav.Provider.Testing']],
    ]) {
      const args = ['build', project, '-c', 'Release', `-p:MoavPackageVersion=${version}`];
      await run('build-consumer', 'dotnet', args, { cwd: work, env: restoreEnv(cache) });
      resolved[basename(project)] = verifyNuGet({
        projectDir: dirname(project),
        cacheDir: cache,
        feedDir: feed.directory,
        version,
        required,
      });
    }
    return resolved;
  });

  await step('provider conformance probe', async () => {
    const { stdout } = await run('provider', 'dotnet', [assembly(projects.provider, 'Moav.Probes.Provider')], {
      cwd: dirname(projects.provider),
      timeoutMs: 120_000,
    });
    const report = JSON.parse(stdout);
    assert.equal(report.passed, true, stdout);
    return report;
  });

  let nodeDir;
  await step('install and compile the npm consumer', async () => {
    nodeDir = await installTypeScriptConsumer(context, feed);
  });

  const catalog = JSON.parse(readFileSync(join(fixtures, 'catalog.json'), 'utf8'));
  const expected = JSON.parse(readFileSync(join(fixtures, 'expected.json'), 'utf8'));
  const wanted = expectedFrom(catalog, expected);
  const consumerArgs = [
    '--operation-capability',
    expected.operation.capability,
    '--operation-input',
    JSON.stringify(expected.operation.input),
  ];
  summary.results = {};
  const example = (name, command, leading, cwd) =>
    step(`${name} example`, () =>
      withGateway(name, async (url) => {
        const args = [...leading, url, ...consumerArgs];
        const { stdout } = await run(name, command, args, { cwd, timeoutMs: 120_000 });
        const result = normalize(JSON.parse(stdout), { slots: SLOTS, intervalMs: expected.intervalMs });
        summary.results[name] = result;
        assert.deepEqual(differences(result, wanted), [], `${name} differs from the shared fixtures`);
      }),
    );

  const consoleAssembly = assembly(projects.console, 'Moav.Examples.Console');
  await example('dotnet', 'dotnet', [consoleAssembly], dirname(projects.console));
  const main = join(nodeDir, 'dist', 'src', 'main.js');
  await example('node24', process.execPath, [main], nodeDir);
  const node20 = process.env.MOAV_NODE20;
  if (node20) {
    const { stdout } = await run('node20-version', node20, ['--version'], { timeoutMs: 30_000 });
    assert.ok(stdout.startsWith('v20.'), `MOAV_NODE20 is ${stdout.trim()}`);
    await example('node20', node20, [main], nodeDir);
  } else {
    summary.steps.push({ name: 'node20 example', status: 'skipped', detail: 'MOAV_NODE20 is not set' });
  }

  await step('examples agree with each other', () => {
    const [first, ...others] = Object.values(summary.results);
    for (const other of others) assert.deepEqual(differences(first, other), [], 'examples disagree');
  });

  await step('browser probe', async () => {
    const script = join(root, 'scripts', 'm6-browser-smoke.mjs');
    const args = [script, '--packages', feed.directory, '--browser', 'chromium'];
    const { stdout } = await run('browser', process.execPath, args, { timeoutMs: 900_000 });
    return JSON.parse(stdout.trim().split('\n').at(-1));
  });
}

/** Removes each artifact in turn and requires the consumer that needs it to fail instead of finding it elsewhere. */
async function isolationNegative(context, packages) {
  const { work, run, step } = context;
  const feed = await step('open the package feed', () => openFeed(context, packages));
  const { version } = feed;
  const projects = copyDotnetConsumers(context, feed);

  await step('runner helpers reject mismatches, timeouts, leaks and foreign origins', async () => {
    const tests = ['compare', 'feed', 'origins', 'process'].map((name) => join(probes, `${name}.test.mjs`));
    await run('helper-tests', process.execPath, ['--test', ...tests], { timeoutMs: 180_000 });
  });

  const without = (name, label) => {
    const directory = join(work, `without-${label}`);
    cpSync(feed.directory, directory, { recursive: true });
    rmSync(join(directory, name));
    return directory;
  };

  for (const [id, project] of [
    ['Moav.Contracts', projects.console],
    ['Moav.Client', projects.console],
    ['Moav.Provider.Abstractions', projects.provider],
    ['Moav.Provider.Testing', projects.provider],
  ]) {
    await step(`a missing ${id} fails the restore`, async () => {
      const directory = without(`${id}.${version}.nupkg`, id);
      const config = join(work, `without-${id}.NuGet.config`);
      nugetConfig(config, directory);
      // Each case has its own cache, so that no earlier case can supply the package.
      const env = restoreEnv(join(work, `cache-without-${id}`));
      const args = ['restore', project, `-p:MoavPackageVersion=${version}`, '--configfile', config, '--force'];
      const missing = new RegExp(`NU110[0-9][^\\n]*${id.replaceAll('.', '\\.')}\\b`);
      await assert.rejects(run('partial-restore', 'dotnet', args, { cwd: work, env }), missing);
      rmSync(join(dirname(project), 'obj'), { recursive: true, force: true });
    });
  }

  await step('a missing npm tarball fails the install', async () => {
    const directory = join(work, 'consumers', 'without-tarball');
    const tarball = feed.tarball.replace(basename(feed.tarball), `absent-${basename(feed.tarball)}`);
    copyTypeScriptConsumer(directory, tarball);
    await assert.rejects(npmInstall(context, directory), /ENOENT[\s\S]*moav-client/);
    assert.ok(!existsSync(join(directory, 'node_modules', '@moav')), '@moav was installed from somewhere else');
  });

  await step('the runner returns nonzero for every incomplete feed', async () => {
    const runner = join(root, 'scripts', 'm6-package-smoke.mjs');
    for (const name of artifactNames(version)) {
      const directory = without(name, `runner-${name}`);
      const output = join(work, `runner-${name}.json`);
      const args = [runner, '--packages', directory, '--suite', 'all', '--output', output];
      await assert.rejects(
        run('incomplete-runner', process.execPath, args, { timeoutMs: 300_000 }),
        (error) => error.message.includes('exited with code 1') && error.message.includes(`missing artifact ${name}`),
      );
      assert.equal(JSON.parse(readFileSync(output, 'utf8')).passed, false);
    }
  });
}

const suites = { all, 'isolation-negative': isolationNegative };

const { values } = parseArgs({
  options: { packages: { type: 'string' }, suite: { type: 'string' }, output: { type: 'string' } },
});
if (!values.packages || !Object.hasOwn(suites, values.suite ?? '')) {
  process.stderr.write(
    'Usage: m6-package-smoke.mjs --packages <dir> --suite all|isolation-negative [--output <file>]\n',
  );
  process.exitCode = 2;
} else {
  const output = resolve(values.output ?? join(root, 'artifacts', 'm6', 'package-smoke', `${values.suite}.json`));
  await execute(`package smoke (${values.suite})`, output, (context) => suites[values.suite](context, values.packages));
}
