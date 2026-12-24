// Packs the public artifacts locally and verifies them. It never publishes to a registry.
// Usage: node scripts/pack-m6.mjs [--output artifacts/m6/packages] [--suffix preview.1]
import { spawnSync } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import {
  baselineVersion,
  checkArtifacts,
  defaultDirectory,
  npmTarballName,
  nugetPackages,
  readTarball,
  repositoryRoot,
} from './check-package-metadata.mjs';

function run(command, args, cwd = repositoryRoot) {
  const result = spawnSync(command, args, { cwd, stdio: 'inherit' });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`${command} ${args[0]} failed (${result.status}).`);
}

// npm is a .cmd shim on Windows, so run its JavaScript entry point with this Node instead of a shell.
function npm(args) {
  const bundled = join(dirname(process.execPath), 'node_modules', 'npm', 'bin', 'npm-cli.js');
  const cli = process.env.npm_execpath ?? (existsSync(bundled) ? bundled : undefined);
  if (cli) run(process.execPath, [cli, ...args]);
  else run('npm', args);
}

function packNuGet(out, version) {
  // ContinuousIntegrationBuild maps source paths so assemblies do not record this checkout's location.
  const properties = [`-p:Version=${version}`, '-p:ContinuousIntegrationBuild=true'];
  for (const id of Object.keys(nugetPackages)) {
    const project = [join('src', id, `${id}.csproj`), '--configuration', 'Release', ...properties];
    // A full rebuild first: assemblies left by an ordinary build would still carry local paths.
    run('dotnet', ['build', ...project, '--no-incremental']);
    run('dotnet', ['pack', ...project, '--no-build', '--output', out]);
  }
}

// Packs from a staging copy so that a prerelease suffix never edits the working tree.
function packNpm(out, version) {
  const source = join(repositoryRoot, 'packages', 'client');
  rmSync(join(source, 'dist'), { recursive: true, force: true });
  npm(['run', 'build', '--workspace', 'packages/client']);
  const stage = mkdtempSync(join(tmpdir(), 'moav-pack-'));
  try {
    for (const name of ['dist', 'README.md', 'CHANGELOG.md']) {
      cpSync(join(source, name), join(stage, name), { recursive: true });
    }
    const manifest = JSON.parse(readFileSync(join(source, 'package.json'), 'utf8'));
    delete manifest.scripts;
    delete manifest.devDependencies;
    writeFileSync(join(stage, 'package.json'), `${JSON.stringify({ ...manifest, version }, null, 2)}\n`);
    npm(['pack', stage, '--pack-destination', out]);
  } finally {
    rmSync(stage, { recursive: true, force: true });
  }
}

// Imports the packed package by name from an isolated folder. Its one dependency resolves from the root node_modules.
function smokeImport(tarball) {
  const smoke = join(repositoryRoot, 'artifacts', 'pack-smoke');
  rmSync(smoke, { recursive: true, force: true });
  try {
    for (const [name, content] of readTarball(readFileSync(tarball))) {
      const path = join(smoke, 'node_modules', '@moav', 'client', name);
      mkdirSync(dirname(path), { recursive: true });
      writeFileSync(path, content);
    }
    const script = `const sdk = await import('@moav/client');
      if (typeof sdk.CommunicationClient !== 'function') throw new Error('CommunicationClient is not exported.');`;
    run(process.execPath, ['--input-type=module', '--eval', script], smoke);
  } finally {
    rmSync(smoke, { recursive: true, force: true });
  }
}

function main() {
  const { values } = parseArgs({ options: { output: { type: 'string' }, suffix: { type: 'string' } } });
  const out = resolve(values.output ?? defaultDirectory);
  const baseline = baselineVersion();
  const declared = JSON.parse(readFileSync(join(repositoryRoot, 'packages', 'client', 'package.json'), 'utf8')).version;
  if (declared !== baseline) {
    throw new Error(`packages/client is ${declared} but Directory.Build.props says ${baseline}.`);
  }
  if (values.suffix !== undefined && !/^[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*$/.test(values.suffix)) {
    throw new Error(`Invalid prerelease suffix '${values.suffix}'.`);
  }
  const version = values.suffix ? `${baseline}-${values.suffix}` : baseline;

  const stage = mkdtempSync(join(tmpdir(), 'moav-artifacts-'));
  try {
    packNuGet(stage, version);
    packNpm(stage, version);
    const problems = checkArtifacts(stage, version);
    if (problems.length > 0) {
      throw new Error(`Package verification failed:\n${problems.map((p) => `- ${p}`).join('\n')}`);
    }
    smokeImport(join(stage, npmTarballName(version)));
    mkdirSync(out, { recursive: true });
    for (const name of readdirSync(stage)) cpSync(join(stage, name), join(out, name));
  } finally {
    rmSync(stage, { recursive: true, force: true });
  }
  console.log(`Packed and verified version ${version} in ${out}. Nothing was published.`);
}

try {
  main();
} catch (error) {
  console.error(`Packing failed: ${error.message}`);
  process.exitCode = 1;
}
