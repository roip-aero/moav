// The M6 gate: builds and tests both SDKs, packs fresh artifacts, checks them and records what was measured.
// Usage: node scripts/verify-m6.mjs [--output <results.json>]
//        node scripts/verify-m6.mjs --check-evidence <m6-evidence.md> --results <results.json>
// Set MOAV_NODE20 to a Node 20 executable to also run the TypeScript example with it.
import assert from 'node:assert/strict';
import { execSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { parseArgs, stripVTControlCharacters } from 'node:util';
import { repositoryRoot } from './check-package-metadata.mjs';
import { baseEnv } from './m6-package-probes/harness.mjs';
import { runProcess } from './m6-package-probes/process.mjs';

const nugetIds = ['Moav.Contracts', 'Moav.Client', 'Moav.Provider.Abstractions', 'Moav.Provider.Testing'];
const gateTests = 'Root Node gate tests';

const readJson = (file) => JSON.parse(readFileSync(file, 'utf8'));
const writeJson = (file, value) => {
  mkdirSync(dirname(file), { recursive: true });
  writeFileSync(file, `${JSON.stringify(value, null, 2)}\n`);
};

async function verify(output) {
  const parent = join(repositoryRoot, 'artifacts', 'm6');
  mkdirSync(parent, { recursive: true });
  const run = mkdtempSync(join(parent, 'run-'));
  const feed = join(run, 'packages');
  const resultsFile = resolve(output ?? join(run, 'verification.json'));
  console.log(`M6 run directory: ${run}`);

  // Only counts, versions and outcomes: no paths or logs, so that the file can be checked in.
  const results = {
    passed: false,
    startedAt: new Date().toISOString(),
    platform: `${process.platform}-${process.arch}`,
    versions: {},
    packages: {},
    stages: [],
    dotnet: {},
    npm: {},
    smoke: {},
  };

  async function stage(name, command, args) {
    console.log(`\n> ${name}`);
    const entry = { name, status: 'failed' };
    results.stages.push(entry);
    const { stdout, stderr } = await runProcess(name, command, args, {
      cwd: repositoryRoot,
      env: { ...baseEnv, NO_COLOR: '1', FORCE_COLOR: '0' },
      timeoutMs: 20 * 60_000,
    });
    process.stdout.write(stdout);
    process.stderr.write(stderr);
    entry.status = 'passed';
    return stripVTControlCharacters(stdout);
  }

  const script = (label, name, ...args) => stage(label, process.execPath, [`scripts/${name}.mjs`, ...args]);

  try {
    measureVersions(results);

    for (const name of testProjects()) {
      const project = `tests/${name}/${name}.csproj`;
      await stage(`build ${name}`, 'dotnet', ['build', project, '-c', 'Release', '-warnaserror']);
      const log = await stage(`test ${name}`, 'dotnet', ['test', '--project', project, '-c', 'Release', '--no-build']);
      results.dotnet[name] = dotnetCounts(log);
    }

    await script('npm build', 'workspaces', 'build');
    // The client test script checks the generated OpenAPI types for drift before running Vitest.
    Object.assign(results.npm, npmCounts(await script('npm test and OpenAPI drift', 'workspaces', 'test')));

    await script('pack', 'pack-m6', '--output', feed);
    const metadata = await script('package metadata', 'check-package-metadata', '--input', feed, '--self-test');
    results.smoke.metadataCorruptions = Number(/all (\d+) deliberately broken copies/.exec(metadata)[1]);
    for (const id of nugetIds) results.packages[id] = packageVersion(feed, id, '.nupkg');
    results.packages['@moav/client'] = packageVersion(feed, 'moav-client', '.tgz', '-');

    // The "all" suite also bundles and runs the installed SDK in Chromium.
    for (const suite of ['isolation-negative', 'all']) {
      const summary = join(run, `${suite}.json`);
      await script(
        `package smoke ${suite}`,
        'm6-package-smoke',
        '--packages',
        feed,
        '--suite',
        suite,
        '--output',
        summary,
      );
    }
    results.smoke.isolation = 'passed';
    const steps = new Map(readJson(join(run, 'all.json')).steps.map((step) => [step.name, step.status]));
    for (const [key, step] of [
      ['provider', 'provider conformance probe'],
      ['dotnet', 'dotnet example'],
      ['node24', 'node24 example'],
      ['node20', 'node20 example'],
      ['browser', 'browser probe'],
    ]) {
      results.smoke[key] = steps.get(step);
    }
    assert.equal(results.smoke.node20, results.versions.node20 ? 'passed' : 'skipped', 'unexpected Node 20 outcome');

    await script('BFF smoke', 'm6-bff-smoke', '--output', join(run, 'bff.json'));
    results.smoke.bff = 'passed';
    results.passed = true;
  } finally {
    results.finishedAt = new Date().toISOString();
    writeJson(resultsFile, results);
    console.log(`\nM6 results: ${resultsFile}`);
  }
  console.log('M6 verification passed.');
}

function measureVersions({ versions }) {
  const text = (command) => execSync(command, { cwd: repositoryRoot, encoding: 'utf8', windowsHide: true }).trim();
  versions.dotnetSdk = text('dotnet --version');
  versions.dotnetRuntime = [...text('dotnet --list-runtimes').matchAll(/^Microsoft\.NETCore\.App (10\.\S+)/gm)]
    .map((match) => match[1])
    .sort((a, b) => a.localeCompare(b, 'en', { numeric: true }))
    .at(-1);
  versions.node = process.version.slice(1);
  versions.npm = text('npm --version');
  const node20 = process.env.MOAV_NODE20;
  versions.node20 = node20 ? text(`"${node20}" --version`).slice(1) : null;
}

function testProjects() {
  const tests = join(repositoryRoot, 'tests');
  return readdirSync(tests)
    .filter((name) => existsSync(join(tests, name, `${name}.csproj`)))
    .sort();
}

function dotnetCounts(log) {
  const count = (label) => {
    const match = new RegExp(`^\\s*${label}: (\\d+)\\s*$`, 'm').exec(log);
    assert.ok(match, `the test summary has no '${label}' count`);
    return Number(match[1]);
  };
  return { passed: count('succeeded'), failed: count('failed'), skipped: count('skipped') };
}

/** Counts per workspace from `workspaces.mjs test`, which runs the root Node tests before the first workspace. */
function npmCounts(log) {
  const [root, ...workspaces] = log.split(/^\[workspaces\] test in /m);
  const tally = (label) => Number(new RegExp(`^\\S+ ${label} (\\d+)`, 'm').exec(root)?.[1]);
  const counts = { [gateTests]: { passed: tally('pass'), failed: tally('fail'), skipped: tally('skipped') } };
  for (const section of workspaces) {
    const directory = section.split(/\r?\n/, 1)[0].trim();
    const summary = /^\s*Tests\s+(.*)\(\d+\)\s*$/m.exec(section)?.[1];
    assert.ok(summary, `${directory} printed no Vitest summary`);
    const count = (label) => Number(new RegExp(`(\\d+) ${label}`).exec(summary)?.[1] ?? 0);
    const { name } = readJson(join(repositoryRoot, directory, 'package.json'));
    counts[name] = { passed: count('passed'), failed: count('failed'), skipped: count('skipped') };
  }
  assert.ok(Object.values(counts[gateTests]).every(Number.isInteger), 'the root Node tests printed no summary');
  return counts;
}

function packageVersion(feed, id, extension, separator = '.') {
  const prefix = `${id}${separator}`;
  const versions = readdirSync(feed)
    .filter((name) => name.startsWith(prefix) && name.endsWith(extension))
    .map((name) => name.slice(prefix.length, -extension.length))
    .filter((version) => /^\d/.test(version));
  assert.equal(versions.length, 1, `expected one ${id} artifact`);
  return versions[0];
}

/** Table rows of a Markdown section, keyed by the first cell, without links, emphasis or digit grouping. */
function table(markdown, header) {
  const lines = markdown.split(/\r?\n/);
  const start = lines.findIndex((line) => line.startsWith(`| ${header} |`));
  assert.ok(start >= 0, `no table headed '${header}'`);
  const rows = new Map();
  for (const line of lines.slice(start + 2)) {
    if (!line.startsWith('|')) break;
    const [key, ...cells] = line
      .split('|')
      .slice(1, -1)
      .map((cell) =>
        cell
          .replace(/\[([^\]]*)\]\([^)]*\)/g, '$1')
          .replace(/[*`]|(?<=\d),(?=\d{3})/g, '')
          .trim(),
      );
    rows.set(key, cells);
  }
  return rows;
}

function checkTable(markdown, header, expected) {
  const actual = table(markdown, header);
  assert.deepEqual(Object.fromEntries(actual), expected, `the '${header}' table differs from the results`);
}

function checkEvidence(evidenceFile, resultsFile) {
  const results = readJson(resultsFile);
  assert.equal(results.passed, true, 'the results are from a failed run');
  const evidence = readFileSync(evidenceFile, 'utf8');
  const directory = dirname(resolve(evidenceFile));
  const requirements = readFileSync(join(directory, 'requirements.md'), 'utf8');
  const section = requirements.split(/^## M6 verification$/m)[1]?.split(/^## /m)[0];
  assert.ok(section, 'requirements.md has no M6 verification section');
  const { versions, smoke } = results;

  // Claiming Node 20 needs a run that used it. A document may say less than a run that had it.
  const documentedNode20 = table(evidence, 'Runtime').get('Node.js 20 consumer')?.[0];
  if (documentedNode20) assert.equal(documentedNode20, versions.node20, 'the Node 20 version was not measured');
  checkTable(evidence, 'Runtime', {
    '.NET SDK': [versions.dotnetSdk],
    '.NET runtime': [versions.dotnetRuntime],
    'Node.js': [versions.node],
    npm: [versions.npm],
    ...(documentedNode20 ? { 'Node.js 20 consumer': [documentedNode20] } : {}),
  });
  checkTable(
    evidence,
    'Package',
    Object.fromEntries(Object.entries(results.packages).map(([name, version]) => [name, [version]])),
  );
  const documentedExample = table(evidence, 'Smoke check').get('Node.js 20 example')?.[0];
  checkTable(evidence, 'Smoke check', {
    'Metadata corruptions rejected': [String(smoke.metadataCorruptions)],
    'Missing-artifact isolation': [smoke.isolation],
    'Provider conformance consumer': [smoke.provider],
    '.NET example': [smoke.dotnet],
    'Node.js 24 example': [smoke.node24],
    'Node.js 20 example': [documentedExample === 'not run locally' ? documentedExample : smoke.node20],
    'Chromium consumer': [smoke.browser],
    'Two-consumer BFF': [smoke.bff],
  });
  assert.equal(Boolean(documentedNode20), documentedExample === 'passed', 'the two Node 20 claims disagree');

  const rows = (counts) => [String(counts.passed), String(counts.failed), String(counts.skipped)];
  const total = (suites) =>
    Object.values(suites).reduce(
      (sum, counts) => ({
        passed: sum.passed + counts.passed,
        failed: sum.failed + counts.failed,
        skipped: sum.skipped + counts.skipped,
      }),
      { passed: 0, failed: 0, skipped: 0 },
    );
  const workspaces = Object.fromEntries(Object.entries(results.npm).filter(([name]) => name !== gateTests));
  const suites = (entries) => Object.fromEntries(Object.entries(entries).map(([name, c]) => [name, rows(c)]));
  checkTable(section, 'Suite', {
    ...suites(results.dotnet),
    '.NET total': rows(total(results.dotnet)),
    ...suites(results.npm),
    'Vitest total': rows(total(workspaces)),
    'npm total': rows(total(results.npm)),
  });

  const documents = ['requirements.md', 'roadmap.md', '../development.md'].map((name) => join(directory, name));
  const links = checkLinks([resolve(evidenceFile), ...documents]);
  console.log(`Evidence matches the results. ${links} relative links resolve.`);
}

/** GitHub's heading anchors: lower case, punctuation removed, spaces as hyphens. */
function anchors(file) {
  return new Set(
    [...readFileSync(file, 'utf8').matchAll(/^#{1,6} +(.+?)\s*$/gm)].map(([, heading]) =>
      heading
        .toLowerCase()
        .replace(/[^\p{L}\p{N} _-]/gu, '')
        .replaceAll(' ', '-'),
    ),
  );
}

function checkLinks(files) {
  const broken = [];
  let checked = 0;
  for (const file of files) {
    for (const [, link] of readFileSync(file, 'utf8').matchAll(/\]\(([^)\s]+)\)/g)) {
      // External links and addresses of a locally running service are not files.
      if (/^[a-z][a-z0-9+.-]*:/i.test(link)) continue;
      const [path, anchor] = link.split('#');
      const target = path ? resolve(dirname(file), path) : file;
      checked++;
      if (!existsSync(target) || (anchor && target.endsWith('.md') && !anchors(target).has(anchor))) {
        broken.push(`${file}: ${link}`);
      }
    }
  }
  assert.deepEqual(broken, [], 'broken relative links');
  return checked;
}

const { values } = parseArgs({
  options: { output: { type: 'string' }, 'check-evidence': { type: 'string' }, results: { type: 'string' } },
});
assert.equal(Boolean(values['check-evidence']), Boolean(values.results), '--check-evidence and --results go together');
if (values['check-evidence']) checkEvidence(values['check-evidence'], values.results);
else await verify(values.output);
