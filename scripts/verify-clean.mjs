// Clean-installation check (CI-01, DEP-01; verification.md "Clean checkout release checks").
// Clones HEAD into a new temporary directory with its own home, NuGet and npm caches and browser download, then
// restores, builds, tests and packs, and consumes both SDKs from isolated examples. Only nuget.org and the public npm
// registry are used. The directory is removed afterwards, also on failure. Nothing is published.
// Usage: node scripts/verify-clean.mjs      (needs Node 24, the pinned .NET SDK, git and network access)
/* global URL */
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const source = fileURLToPath(new URL('../', import.meta.url));

function capture(args) {
  const result = spawnSync('git', ['-C', source, ...args], { encoding: 'utf8' });
  if (result.status !== 0) throw new Error(`git ${args[0]} failed: ${result.stderr ?? result.error?.message}`);
  return result.stdout.trim();
}

/** The inherited environment without anything that could add a feed, a registry, a credential or a warm cache. */
function isolatedEnvironment(work) {
  const directory = (name) => {
    const full = path.join(work, name);
    mkdirSync(full, { recursive: true });
    return full;
  };
  const home = directory('home');
  const temporary = directory('tmp');
  // Both files stay empty: they stand in for the machine's own npm configuration.
  for (const name of ['npmrc', 'npmrc-global']) writeFileSync(path.join(work, name), '');
  const own = {
    HOME: home,
    USERPROFILE: home,
    APPDATA: directory('home/roaming'),
    LOCALAPPDATA: directory('home/local'),
    DOTNET_CLI_HOME: home,
    TMP: temporary,
    TEMP: temporary,
    TMPDIR: temporary,
    NUGET_PACKAGES: directory('nuget/packages'),
    NUGET_HTTP_CACHE_PATH: directory('nuget/http'),
    NUGET_PLUGINS_CACHE_PATH: directory('nuget/plugins'),
    NUGET_SCRATCH: directory('nuget/scratch'),
    npm_config_cache: directory('npm-cache'),
    npm_config_userconfig: path.join(work, 'npmrc'),
    npm_config_globalconfig: path.join(work, 'npmrc-global'),
    npm_config_registry: 'https://registry.npmjs.org/',
    PLAYWRIGHT_BROWSERS_PATH: directory('browsers'),
    DOTNET_NOLOGO: '1',
    DOTNET_CLI_TELEMETRY_OPTOUT: '1',
    // Build servers would outlive the run and hold files in the directory that is removed.
    DOTNET_CLI_USE_MSBUILD_SERVER: '0',
    MSBUILDDISABLENODEREUSE: '1',
    UseSharedCompilation: 'false',
  };
  // Windows ignores the case of variable names, so an inherited spelling must not survive next to the new one.
  const replaced = new Set(Object.keys(own).map((name) => name.toUpperCase()));
  const inherited = Object.entries(process.env).filter(
    ([name]) =>
      !replaced.has(name.toUpperCase()) &&
      !/^(npm_|nuget_|restore|vss_nuget|node_auth_token|npm_token|playwright_)/i.test(name),
  );
  return { ...Object.fromEntries(inherited), ...own };
}

// Applies to every directory below the work directory, so it hides the machine's and the user's package sources.
const nugetConfig = `<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
  <packageSourceMapping><clear /></packageSourceMapping>
</configuration>
`;

// npm is a .cmd shim on Windows, so run its JavaScript entry point with this Node.
function npmCli() {
  const prefix = path.dirname(process.execPath);
  const cli = [
    path.join(prefix, 'node_modules', 'npm', 'bin', 'npm-cli.js'),
    path.join(prefix, '..', 'lib', 'node_modules', 'npm', 'bin', 'npm-cli.js'),
  ].find((candidate) => existsSync(candidate));
  if (!cli) throw new Error('Cannot find npm next to this Node executable.');
  return cli;
}

function main() {
  if (!process.version.startsWith('v24.')) throw new Error(`Node 24 is needed; this is ${process.version}.`);
  const commit = capture(['rev-parse', 'HEAD']);
  if (capture(['status', '--porcelain']) !== '') {
    console.log('Note: uncommitted changes are NOT checked; only the committed HEAD is cloned.');
  }
  const npm = npmCli();
  const work = realpathSync(mkdtempSync(path.join(tmpdir(), 'moav-clean-')));
  // The interrupted child ends first; its failed step then leads to the removal below.
  for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => {});
  console.log(`Checking ${commit} in ${work}`);

  try {
    const repository = path.join(work, 'repo');
    const env = isolatedEnvironment(work);
    writeFileSync(path.join(work, 'NuGet.config'), nugetConfig);

    const step = (name, command, args, options = {}) => {
      console.log(`\n== ${name}`);
      const result = spawnSync(command, args, { cwd: repository, env, stdio: 'inherit', ...options });
      if (result.error) throw result.error;
      if (result.status !== 0) {
        throw new Error(`Step '${name}' failed (${result.signal ?? `exit ${result.status}`}).`);
      }
    };
    const node = (name, ...args) => step(name, process.execPath, args);
    const dotnet = (name, ...args) => step(name, 'dotnet', args);

    // git runs with the caller's environment, which may hold the settings it needs to read this checkout.
    const gitOptions = { cwd: work, env: process.env };
    step('clone', 'git', ['clone', '--quiet', '--no-local', '--no-checkout', source, repository], gitOptions);
    step('checkout HEAD', 'git', ['checkout', '--quiet', '--detach', commit], { env: process.env });

    dotnet('dotnet tool restore', 'tool', 'restore');
    dotnet('dotnet restore', 'restore', 'Moav.slnx');
    dotnet('dotnet build', 'build', 'Moav.slnx', '-c', 'Release', '--no-restore');
    node('npm ci', npm, 'ci', '--no-audit', '--no-fund');
    node('npm build', npm, 'run', 'build');
    dotnet('dotnet test', 'test', '--solution', 'Moav.slnx', '-c', 'Release', '--no-build');
    node('npm test', npm, 'test');
    const packages = path.join('artifacts', 'm6', 'packages');
    node('pack both SDKs', 'scripts/pack-m6.mjs', '--output', packages);
    node('install Chromium', 'node_modules/playwright/cli.js', 'install', 'chromium');
    for (const suite of ['isolation-negative', 'all']) {
      node(`consume the packages (${suite})`, 'scripts/m6-package-smoke.mjs', '--packages', packages, '--suite', suite);
    }
  } finally {
    rmSync(work, { recursive: true, force: true, maxRetries: 20, retryDelay: 250 });
    console.log(`\nRemoved ${work}`);
  }
  console.log(`Clean installation of ${commit} passed.`);
}

try {
  main();
} catch (error) {
  console.error(`verify-clean failed: ${error.message}`);
  process.exitCode = 1;
}
