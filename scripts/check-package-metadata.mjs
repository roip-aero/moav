// Verifies the packed M6 artifacts: exactly four NuGet packages and one npm tarball, coordinated versions, required
// files, allowlisted contents and dependencies. Exits 1 and lists every problem otherwise.
// With --self-test it also proves the rules reject deliberately broken in-memory copies of those artifacts.
// Usage: node scripts/check-package-metadata.mjs [--input artifacts/m6/packages] [--version 0.1.0] [--self-test]
import { Buffer } from 'node:buffer';
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join, posix, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';
import { gunzipSync, inflateRawSync } from 'node:zlib';

export const repositoryRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');
export const defaultDirectory = join(repositoryRoot, 'artifacts', 'm6', 'packages');

// Package ID to every dependency it may declare. Anything else (gateway, storage, concrete provider, UI, Aspire,
// hosting, ...) is rejected.
export const nugetPackages = {
  'Moav.Contracts': [],
  'Moav.Provider.Abstractions': ['Moav.Contracts'],
  'Moav.Provider.Testing': ['Moav.Contracts', 'Moav.Provider.Abstractions'],
  'Moav.Client': [
    'Moav.Contracts',
    'Microsoft.AspNetCore.SignalR.Client',
    'Microsoft.Extensions.DependencyInjection.Abstractions',
    'Microsoft.Extensions.Logging.Abstractions',
    'Microsoft.Extensions.Options',
  ],
};
const npmDependencies = ['@microsoft/signalr'];

/** The coordinated version baseline, shared by every .NET project and the npm package. */
export function baselineVersion() {
  const props = readFileSync(join(repositoryRoot, 'Directory.Build.props'), 'utf8');
  const version = /<VersionPrefix>([^<]+)<\/VersionPrefix>/.exec(props)?.[1];
  if (!version) throw new Error('Directory.Build.props declares no VersionPrefix.');
  return version;
}

export const npmTarballName = (version) => `moav-client-${version}.tgz`;

/** Entry name to content of a zip archive (no zip64, which packages this small never need). */
function readZip(buffer) {
  let end = buffer.length - 22;
  while (end >= 0 && buffer.readUInt32LE(end) !== 0x06054b50) end--;
  if (end < 0) throw new Error('not a zip archive');
  const files = new Map();
  let offset = buffer.readUInt32LE(end + 16);
  for (let i = 0; i < buffer.readUInt16LE(end + 10); i++) {
    const method = buffer.readUInt16LE(offset + 10);
    const size = buffer.readUInt32LE(offset + 20);
    const nameLength = buffer.readUInt16LE(offset + 28);
    const local = buffer.readUInt32LE(offset + 42);
    const name = buffer.toString('utf8', offset + 46, offset + 46 + nameLength);
    const start = local + 30 + buffer.readUInt16LE(local + 26) + buffer.readUInt16LE(local + 28);
    const data = buffer.subarray(start, start + size);
    if (!name.endsWith('/')) files.set(name, method === 0 ? data : inflateRawSync(data));
    offset += 46 + nameLength + buffer.readUInt16LE(offset + 30) + buffer.readUInt16LE(offset + 32);
  }
  return files;
}

/** Entry name (without the leading "package/") to content of an npm tarball. */
export function readTarball(buffer) {
  const tar = gunzipSync(buffer);
  const files = new Map();
  const text = (start, length) => tar.toString('utf8', start, start + length).split('\0')[0];
  let longName;
  for (let offset = 0; offset + 512 <= tar.length && tar[offset] !== 0;) {
    const size = parseInt(text(offset + 124, 12).trim() || '0', 8);
    const type = text(offset + 156, 1) || '0';
    const data = tar.subarray(offset + 512, offset + 512 + size);
    if (type === 'x') {
      longName = /\d+ path=([^\n]*)\n/.exec(data.toString('utf8'))?.[1];
    } else if (type === 'L') {
      longName = data.toString('utf8').split('\0')[0];
    } else if (type === '0') {
      const prefix = text(offset + 345, 155);
      const name = longName ?? (prefix ? `${prefix}/${text(offset, 100)}` : text(offset, 100));
      files.set(name.replace(/^package\//, ''), data);
      longName = undefined;
    }
    offset += 512 + Math.ceil(size / 512) * 512;
  }
  return files;
}

/** A packed file must not carry the path of the workspace that built it. */
function embedsRepositoryPath(content) {
  return [repositoryRoot, repositoryRoot.replaceAll('\\', '/')].some((path) =>
    content.includes(Buffer.from(path, 'utf8')),
  );
}

function checkNuGet(id, files, version, fail) {
  const nuspec = files.get(`${id}.nuspec`)?.toString('utf8');
  const required = [`${id}.nuspec`, 'README.md', `lib/net10.0/${id}.dll`, `lib/net10.0/${id}.xml`];
  for (const name of required) if (!files.has(name)) fail(`missing ${name}`);
  for (const [name, content] of files) {
    const container = /^(\[Content_Types\]\.xml|_rels\/\.rels|package\/services\/metadata\/.+\.psmdcp)$/;
    if (!required.includes(name) && !container.test(name)) fail(`unexpected file ${name}`);
    if (embedsRepositoryPath(content)) fail(`${name} embeds a local repository path`);
  }
  if (!nuspec) return;

  const element = (name) => new RegExp(`<${name}>([^<]*)</${name}>`).exec(nuspec)?.[1].trim();
  if (element('id') !== id) fail(`nuspec id is ${element('id')}`);
  if (element('version') !== version) fail(`version ${element('version')} is not ${version}`);
  if (!element('authors')) fail('nuspec has no authors');
  if (!element('description')) fail('nuspec has no description');
  if (element('readme') !== 'README.md') fail('nuspec does not name README.md as its readme');
  if (nuspec.includes('<frameworkReference')) fail('forbidden shared framework reference');
  for (const [dependency] of nuspec.matchAll(/<dependency\s[^>]*>/g)) {
    const name = /\sid="([^"]*)"/.exec(dependency)?.[1];
    const range = /\sversion="([^"]*)"/.exec(dependency)?.[1];
    if (!nugetPackages[id].includes(name)) fail(`forbidden dependency ${name}`);
    else if (name in nugetPackages && range !== version) fail(`internal dependency ${name} ${range} is not ${version}`);
  }
}

// Import and re-export statements as the TypeScript compiler emits them, plus dynamic imports.
const specifiers = [
  /^[ \t]*(?:import|export)\b[^'"\n;=(]*?\bfrom\s*['"]([^'"\n]+)['"]/gm,
  /^[ \t]*import\s*['"]([^'"\n]+)['"]/gm,
  /\bimport\(\s*['"]([^'"\n]+)['"]\s*\)/g,
];

function checkNpm(files, version, fail) {
  const required = (name) => {
    if (!files.has(name)) fail(`missing ${name}`);
  };
  required('package.json');
  required('README.md');
  required('CHANGELOG.md');
  if (!files.has('package.json')) return;

  const manifest = JSON.parse(files.get('package.json').toString('utf8'));
  if (manifest.name !== '@moav/client') fail(`package name is ${manifest.name}`);
  if (manifest.version !== version) fail(`version ${manifest.version} is not ${version}`);
  if (manifest.type !== 'module') fail('type is not "module"');
  if (manifest.engines?.node !== '>=20') fail('engines.node is not ">=20"');
  for (const section of ['dependencies', 'peerDependencies', 'optionalDependencies']) {
    for (const [name, spec] of Object.entries(manifest[section] ?? {})) {
      if (!npmDependencies.includes(name)) fail(`forbidden dependency ${name}`);
      if (/^(workspace|file|link):/.test(spec)) fail(`workspace-only dependency ${name}: ${spec}`);
    }
  }

  const entry = manifest.exports?.['.'];
  if (!entry?.import || !entry?.types) fail('exports["."] needs "import" and "types"');
  for (const target of [entry?.import, entry?.types, manifest.main, manifest.types]) {
    if (target) required(posix.normalize(target));
    else fail('main, types and exports targets must all be declared');
  }

  for (const [name, content] of files) {
    const allowed = /^(package\.json|README\.md|CHANGELOG\.md|dist\/.+\.(js|js\.map|d\.ts))$/;
    if (!allowed.test(name) || /\.(test|spec)\./.test(name)) fail(`unexpected file ${name}`);
    if (embedsRepositoryPath(content)) fail(`${name} embeds a local repository path`);

    const script = name.endsWith('.js');
    if (!script && !name.endsWith('.d.ts')) continue;
    const code = content.toString('utf8');
    if (script) {
      const stem = name.slice(0, -'.js'.length);
      required(`${stem}.d.ts`);
      required(`${name}.map`);
      if (!code.includes(`//# sourceMappingURL=${posix.basename(name)}.map`))
        fail(`${name} does not link its source map`);
      const map = JSON.parse(files.get(`${name}.map`)?.toString('utf8') ?? 'null');
      if (map && !(map.sources?.length && map.sourcesContent?.length === map.sources.length))
        fail(`${name}.map does not embed its sources`);
    }
    for (const pattern of specifiers) {
      for (const [, specifier] of code.matchAll(pattern)) {
        if (specifier.startsWith('.')) {
          const target = posix.join(posix.dirname(name), specifier);
          const resolved = script ? target : target.replace(/\.js$/, '.d.ts');
          if (!files.has(resolved)) fail(`${name} imports missing ${specifier}`);
        } else if (!npmDependencies.includes(specifier) && !specifier.startsWith('node:')) {
          fail(`${name} imports undeclared package ${specifier}`);
        }
      }
    }
  }
}

// Each case breaks one thing in a copy of a packed artifact and names the problem the rules must then report.
function nugetCases(id, version) {
  const nuspec = `${id}.nuspec`;
  const rewrite = (files, from, to) => {
    const text = files.get(nuspec).toString('utf8');
    files.set(nuspec, Buffer.from(text.replace(from, to)));
  };
  return [
    ...[nuspec, 'README.md', `lib/net10.0/${id}.dll`, `lib/net10.0/${id}.xml`].map((name) => [
      `missing ${name}`,
      (files) => files.delete(name),
    ]),
    [
      'version 0.0.0-mismatch is not',
      (files) => rewrite(files, `<version>${version}</version>`, '<version>0.0.0-mismatch</version>'),
    ],
    [
      'forbidden dependency Moav.Gateway',
      (files) => rewrite(files, '</metadata>', `<dependency id="Moav.Gateway" version="${version}" /></metadata>`),
    ],
    ['unexpected file content/history.db', (files) => files.set('content/history.db', Buffer.from('invented'))],
  ];
}

function npmCases() {
  const manifest = (change) => (files) => {
    const value = JSON.parse(files.get('package.json').toString('utf8'));
    change(value);
    files.set('package.json', Buffer.from(JSON.stringify(value)));
  };
  return [
    ...['package.json', 'README.md', 'CHANGELOG.md', 'dist/index.js', 'dist/index.d.ts', 'dist/index.js.map'].map(
      (name) => [`missing ${name}`, (files) => files.delete(name)],
    ),
    ['version 0.0.0-mismatch is not', manifest((value) => (value.version = '0.0.0-mismatch'))],
    ['engines.node', manifest((value) => delete value.engines)],
    ['forbidden dependency vue', manifest((value) => (value.dependencies = { vue: '3.0.0' }))],
    ['unexpected file .env', (files) => files.set('.env', Buffer.from('invented'))],
  ];
}

/**
 * Proves the rules can fail: every deliberately broken in-memory copy of a packed artifact must be reported.
 * The artifacts on disk are only read. Run it on artifacts that already pass checkArtifacts.
 */
export function selfTest(directory, version) {
  const targets = [
    ...Object.keys(nugetPackages).map((id) => ({
      label: id,
      files: readZip(readFileSync(join(directory, `${id}.${version}.nupkg`))),
      check: (files, fail) => checkNuGet(id, files, version, fail),
      cases: nugetCases(id, version),
    })),
    {
      label: '@moav/client',
      files: readTarball(readFileSync(join(directory, npmTarballName(version)))),
      check: (files, fail) => checkNpm(files, version, fail),
      cases: npmCases(),
    },
  ];

  const failures = [];
  let count = 0;
  for (const { label, files, check, cases } of targets) {
    for (const [expected, mutate] of cases) {
      const copy = new Map(files);
      const problems = [];
      mutate(copy);
      check(copy, (message) => problems.push(message));
      count++;
      if (!problems.some((problem) => problem.includes(expected))) {
        failures.push(`${label}: the rules did not report "${expected}"`);
      }
    }
  }
  return { count, failures };
}

/** Every problem with the artifacts in a directory, as readable lines. */
export function checkArtifacts(directory, version) {
  const problems = [];
  const expected = [...Object.keys(nugetPackages).map((id) => `${id}.${version}.nupkg`), npmTarballName(version)];
  const actual = readdirSync(directory);
  for (const name of actual) {
    if (!expected.includes(name)) problems.push(`unexpected artifact ${name}`);
  }

  const inspect = (file, label, check) => {
    if (!actual.includes(file)) {
      problems.push(`missing artifact ${file}`);
      return;
    }
    const fail = (message) => problems.push(`${label}: ${message}`);
    try {
      check(readFileSync(join(directory, file)), fail);
    } catch (error) {
      fail(`cannot be read (${error.message})`);
    }
  };
  for (const id of Object.keys(nugetPackages)) {
    inspect(`${id}.${version}.nupkg`, id, (data, fail) => checkNuGet(id, readZip(data), version, fail));
  }
  inspect(npmTarballName(version), '@moav/client', (data, fail) => checkNpm(readTarball(data), version, fail));
  return problems;
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  try {
    main();
  } catch (error) {
    console.error(`Package verification failed: ${error.message}`);
    process.exitCode = 1;
  }
}

function main() {
  const { values } = parseArgs({
    options: { input: { type: 'string' }, version: { type: 'string' }, 'self-test': { type: 'boolean' } },
  });
  const directory = resolve(values.input ?? defaultDirectory);
  const version = values.version ?? baselineVersion();
  const report = (title, problems) => {
    console.error(`${title}:\n${problems.map((p) => `- ${p}`).join('\n')}`);
    process.exitCode = 1;
  };

  const problems = checkArtifacts(directory, version);
  if (problems.length > 0) return report('Package verification failed', problems);
  console.log(`Verified 4 NuGet packages and 1 npm tarball at version ${version}.`);

  if (!values['self-test']) return;
  const { count, failures } = selfTest(directory, version);
  if (failures.length > 0) return report('Self-test failed', failures);
  console.log(`Self-test passed: all ${count} deliberately broken copies were rejected.`);
}
