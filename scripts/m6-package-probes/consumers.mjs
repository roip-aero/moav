// Consumers that exist only outside the repository and install Moav from a copy of the packed artifacts.
import { createHash } from 'node:crypto';
import { cpSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { basename, dirname, join, resolve } from 'node:path';
import { npmTarballName } from '../check-package-metadata.mjs';
import { artifactNames, readFeed } from './feed.mjs';
import { baseEnv, probes, root } from './harness.mjs';
import { verifyNpm } from './origins.mjs';

/** Verifies the artifacts in `packages` and copies them into the owned directory, the only Moav source from then on. */
export function openFeed({ work, summary }, packages) {
  const source = resolve(packages);
  const version = readFeed(source);
  const directory = join(work, 'feed');
  mkdirSync(directory);
  summary.version = version;
  summary.artifacts = {};
  for (const name of artifactNames(version)) {
    cpSync(join(source, name), join(directory, name));
    summary.artifacts[name] = createHash('sha512')
      .update(readFileSync(join(directory, name)))
      .digest('base64');
  }
  return { directory, version, tarball: join(directory, npmTarballName(version)) };
}

export const copySources = (from, to) =>
  cpSync(from, to, {
    recursive: true,
    filter: (path) => !['bin', 'obj', 'dist', 'node_modules', 'test'].includes(basename(path)),
  });

export function nugetConfig(path, feed) {
  writeFileSync(
    path,
    `<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="moav-local" value="${feed}" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
  <packageSourceMapping>
    <clear />
    <packageSource key="moav-local"><package pattern="Moav.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
`,
  );
}

/** Copies the console example and the provider probe next to build files that hide everything above them. */
export function copyDotnetConsumers({ work }, feed) {
  const consoleDir = join(work, 'consumers', 'console');
  const providerDir = join(work, 'consumers', 'provider');
  copySources(join(root, 'examples', 'dotnet', 'Moav.Examples.Console'), consoleDir);
  copySources(join(probes, 'provider'), providerDir);
  cpSync(join(root, 'global.json'), join(work, 'global.json'));
  for (const name of ['Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props']) {
    writeFileSync(join(work, name), '<Project />\n');
  }
  nugetConfig(join(work, 'NuGet.config'), feed.directory);
  return {
    console: join(consoleDir, 'Moav.Examples.Console.csproj'),
    provider: join(providerDir, 'Moav.Probes.Provider.csproj'),
  };
}

// npm is a .cmd shim on Windows, so run its JavaScript entry point with this Node.
function npmCli() {
  const prefix = dirname(process.execPath);
  const candidates = [
    process.env.npm_execpath,
    join(prefix, 'node_modules', 'npm', 'bin', 'npm-cli.js'),
    join(prefix, '..', 'lib', 'node_modules', 'npm', 'bin', 'npm-cli.js'),
  ];
  const cli = candidates.find((path) => path && existsSync(path));
  if (!cli) throw new Error('Cannot find npm next to this Node executable.');
  return cli;
}

/** Copies the TypeScript example and points its only Moav dependency at the tarball. */
export function copyTypeScriptConsumer(directory, tarball) {
  copySources(join(root, 'examples', 'typescript'), directory);
  cpSync(join(probes, 'browser', 'main.ts'), join(directory, 'src', 'browser', 'main.ts'));
  const manifest = JSON.parse(readFileSync(join(directory, 'package.json'), 'utf8'));
  delete manifest.scripts;
  manifest.dependencies = { '@moav/client': `file:${tarball.replaceAll('\\', '/')}` };
  manifest.devDependencies = { '@types/node': '~20.19.0', typescript: '~5.9.3' };
  writeFileSync(join(directory, 'package.json'), `${JSON.stringify(manifest, null, 2)}\n`);
  // Only the tarball may provide @moav packages.
  writeFileSync(join(directory, '.npmrc'), '@moav:registry=http://127.0.0.1:9/\n');
}

const npmEnv = () => Object.fromEntries(Object.entries(baseEnv).filter(([name]) => !/^npm_/i.test(name)));

export const npmInstall = ({ run }, directory) =>
  run('npm-install', process.execPath, [npmCli(), 'install', '--no-audit', '--no-fund', '--workspaces=false'], {
    cwd: directory,
    env: npmEnv(),
  });

/** Installs and compiles the TypeScript consumer, and returns its directory. */
export async function installTypeScriptConsumer(context, feed) {
  const directory = join(context.work, 'consumers', 'typescript');
  copyTypeScriptConsumer(directory, feed.tarball);
  await npmInstall(context, directory);
  verifyNpm({ consumerDir: directory, tarball: feed.tarball, version: feed.version });
  const tsc = join(directory, 'node_modules', 'typescript', 'bin', 'tsc');
  await context.run('tsc', process.execPath, [tsc, '-p', 'tsconfig.json'], { cwd: directory, env: npmEnv() });
  return directory;
}
