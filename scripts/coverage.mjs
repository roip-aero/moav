// Branch coverage gates (CI-01; verification.md "Test suites"). Generated code is excluded.
// Usage: node scripts/coverage.mjs                 runs the .NET and TypeScript tests under coverage and gates them
//        node scripts/coverage.mjs --self-test     proves on fixture reports that the gates pass and fail
//        node scripts/coverage.mjs --cobertura <file> --vitest <file> [--gates <file>]   gates existing reports
// A group below its target may be recorded in coverage-gates.json as an open shortfall. It then gates at its measured
// value rounded down, so that it cannot get worse, and is reported as not met.
/* global URL */
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';

const root = fileURLToPath(new URL('../', import.meta.url));
const script = fileURLToPath(import.meta.url);
const gatesFile = path.join(root, 'scripts', 'coverage-gates.json');
const output = path.join(root, 'artifacts', 'coverage');

const ordering = /(^|\/)src\/Moav\.Application\/(Ingestion|Live|Requests\/Admission|Requests\/Execution)\//;

/** The first group that claims a file owns it, so "application services" is the rest of Moav.Application. */
const groups = [
  {
    id: 'core',
    name: 'Domain, ordering, quality and request lifecycle',
    target: 90,
    report: 'dotnet',
    owns: (file) => /(^|\/)src\/Moav\.Domain\//.test(file) || ordering.test(file),
  },
  {
    id: 'csharpSdk',
    name: 'C# SDK core and recovery',
    target: 85,
    report: 'dotnet',
    owns: (file) => /(^|\/)src\/Moav\.Client\//.test(file),
  },
  {
    id: 'typescriptSdk',
    name: 'TypeScript SDK core and recovery',
    target: 85,
    report: 'typescript',
    owns: (file) => /(^|\/)packages\/client\/src\//.test(file),
  },
  {
    id: 'application',
    name: 'Application services',
    target: 80,
    report: 'dotnet',
    owns: (file) => /(^|\/)src\/Moav\.Application\//.test(file),
  },
];

const generated = (file) => /(^|\/)(obj|generated)\/|\.g(\.i)?\.cs$|\.generated\.cs$/i.test(file);
const slashes = (file) => file.replaceAll('\\', '/');
const decodeXml = (text) => text.replaceAll('&lt;', '<').replaceAll('&gt;', '>').replaceAll('&amp;', '&');
const attribute = (tag, name) => new RegExp(`\\s${name}="([^"]*)"`).exec(tag)?.[1];

/** Branch counts per file from a Cobertura report. Only the class-level lines count; method lines repeat them. */
function readCobertura(text) {
  const branches = new Map();
  // File names are relative to the report's source directory when it names exactly one.
  const sources = [...text.matchAll(/<source>([^<]*)<\/source>/g)].map(([, source]) => slashes(decodeXml(source)));
  const base = sources.length === 1 ? sources[0].replace(/\/?$/, '/') : '';
  for (const [, tag, body] of text.matchAll(/<class(\s[^>]*)>([\s\S]*?)<\/class>/g)) {
    const name = slashes(decodeXml(attribute(tag, 'filename') ?? ''));
    const file = /^([a-z]:)?\//i.test(name) ? name : base + name;
    for (const [line] of body.replace(/<methods>[\s\S]*?<\/methods>/g, '').matchAll(/<line\s[^>]*>/g)) {
      const counts = /\((\d+)\/(\d+)\)/.exec(attribute(line, 'condition-coverage') ?? '');
      if (!counts) continue;
      const key = `${file}\0${attribute(tag, 'name')}\0${attribute(line, 'number')}`;
      const previous = branches.get(key);
      branches.set(key, {
        file,
        covered: Math.max(Number(counts[1]), previous?.covered ?? 0),
        total: Math.max(Number(counts[2]), previous?.total ?? 0),
      });
    }
  }
  return [...branches.values()];
}

/** Branch counts per file from Vitest's json-summary report. */
const readVitest = (text) =>
  Object.entries(JSON.parse(text))
    .filter(([file]) => file !== 'total')
    .map(([file, summary]) => ({ file: slashes(file), ...summary.branches }));

function readGates(file) {
  const { shortfalls } = JSON.parse(readFileSync(file, 'utf8'));
  for (const [id, floor] of Object.entries(shortfalls)) {
    const group = groups.find((candidate) => candidate.id === id);
    assert.ok(group, `${file}: unknown group '${id}'`);
    assert.ok(
      Number.isInteger(floor) && floor >= 0 && floor < group.target,
      `${file}: the floor of '${id}' must be a whole number below its target ${group.target}`,
    );
  }
  return shortfalls;
}

/** Prints measured against target for every group and returns whether all of them pass their gate. */
function gate(reports, shortfalls) {
  const totals = new Map(groups.map((group) => [group.id, { covered: 0, total: 0 }]));
  for (const [report, files] of Object.entries(reports)) {
    for (const { file, covered, total } of files) {
      if (generated(file)) continue;
      const group = groups.find((candidate) => candidate.report === report && candidate.owns(file));
      if (!group) continue;
      totals.get(group.id).covered += covered;
      totals.get(group.id).total += total;
    }
  }

  const open = [];
  let passed = true;
  console.log('\nBranch coverage (generated code excluded)');
  for (const { id, name, target } of groups) {
    const { covered, total } = totals.get(id);
    if (total === 0) {
      console.log(`FAIL       ${name}: the report holds no branches of this group`);
      passed = false;
      continue;
    }
    const measured = (100 * covered) / total;
    const met = measured >= target;
    const limit = met ? target : (shortfalls[id] ?? target);
    const ok = measured >= limit;
    passed &&= ok;
    const status = !ok ? 'FAIL     ' : met ? 'met      ' : 'SHORTFALL';
    // Truncated, so that a value just below a gate never prints as the gate.
    const shown = (Math.floor(measured * 100) / 100).toFixed(2);
    console.log(`${status}  ${name}: ${shown}% (${covered}/${total}), target ${target}%, gate ${limit}%`);
    if (!met) open.push(`${name}: ${shown}% of ${target}% (NOT met)`);
    else if (id in shortfalls) console.log(`           ${id} now meets its target; remove it from the shortfalls.`);
  }
  if (open.length > 0) console.log(`\nOpen shortfalls:\n${open.map((line) => `- ${line}`).join('\n')}`);
  console.log(passed ? '\nCoverage gates passed.' : '\nCoverage gates FAILED.');
  return passed;
}

function run(command, args, cwd = root) {
  console.log(`\n> ${path.basename(command)} ${args.join(' ')}`);
  const result = spawnSync(command, args, {
    cwd,
    stdio: 'inherit',
    // Build servers would outlive the run.
    env: { ...process.env, MSBUILDDISABLENODEREUSE: '1', UseSharedCompilation: 'false' },
  });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`${path.basename(command)} ${args[0]} failed (${result.status}).`);
}

// The AppHost and BFF tests drive processes and an example application, and the architecture tests run no product code.
const excludedSuites = ['Moav.AppHost.Tests', 'Moav.Architecture.Tests', 'Moav.Examples.Bff.Tests'];

function measureDotnet() {
  run('dotnet', ['tool', 'restore']);
  const suites = readdirSync(path.join(root, 'tests'))
    .filter((name) => name.endsWith('.Tests') && !excludedSuites.includes(name))
    .sort();
  // Each suite adds its hits to the results of the suites before it, so that the last report unites them all.
  const merged = path.join(output, 'dotnet.cobertura.xml');
  let previous;
  for (const [index, name] of suites.entries()) {
    const project = `tests/${name}/${name}.csproj`;
    run('dotnet', ['build', project, '-c', 'Release']);
    const assembly = path.join(root, 'tests', name, 'bin', 'Release', 'net10.0', `${name}.dll`);
    const last = index === suites.length - 1;
    const results = last ? merged : path.join(output, `${name}.json`);
    run('dotnet', [
      'coverlet',
      assembly,
      '--target',
      'dotnet',
      // One argument, so that coverlet does not read the test options as its own.
      '--targetargs',
      `test --project ${project} -c Release --no-build`,
      '--include',
      '[Moav.*]*',
      '--exclude',
      '[*.Tests]*',
      '--exclude-by-attribute',
      'GeneratedCodeAttribute',
      ...(previous ? ['--merge-with', previous] : []),
      '--format',
      last ? 'cobertura' : 'json',
      '--output',
      results,
    ]);
    previous = results;
  }
  return merged;
}

function measureTypeScript() {
  const client = path.join(root, 'packages', 'client');
  const manifest = createRequire(path.join(client, 'package.json')).resolve('vitest/package.json');
  const directory = path.join(output, 'typescript');
  const vitest = path.join(path.dirname(manifest), 'vitest.mjs');
  const options = ['--config', 'vitest.coverage.config.ts', `--coverage.reportsDirectory=${directory}`];
  run(process.execPath, [vitest, 'run', ...options], client);
  return path.join(directory, 'coverage-summary.json');
}

/** Keys that occur twice in one object of a JSON text; a parser silently keeps only the last of them. */
function duplicateKeys(text) {
  const objects = [];
  const found = [];
  for (const [token, string, colon] of text.matchAll(/("(?:[^"\\]|\\.)*")(\s*:)?|[{}]/g)) {
    if (token === '{') objects.push(new Set());
    else if (token === '}') objects.pop();
    else if (colon) {
      const keys = objects.at(-1);
      if (keys.has(string)) found.push(JSON.parse(string));
      keys.add(string);
    }
  }
  return found;
}

function selfTest() {
  const fixtures = path.join(root, 'scripts', 'coverage-fixtures');
  const work = mkdtempSync(path.join(tmpdir(), 'moav-coverage-'));
  const fixture = (name) => path.join(fixtures, `${name}.cobertura.xml`);
  const check = (cobertura, vitest, shortfalls) => {
    const gates = path.join(work, 'gates.json');
    writeFileSync(gates, JSON.stringify({ shortfalls }));
    const args = [
      script,
      '--cobertura',
      path.isAbsolute(cobertura) ? cobertura : fixture(cobertura),
      '--vitest',
      path.join(fixtures, `${vitest}.vitest.json`),
      '--gates',
      gates,
    ];
    const { status, stdout, stderr } = spawnSync(process.execPath, args, { encoding: 'utf8' });
    return { status, text: stdout + stderr };
  };
  const cases = {
    'the tool manifest names each tool once, and only the tool this script runs'() {
      assert.deepEqual(duplicateKeys('{"a":{"b":1},"c":{"b":"{","b":2}}'), ['b']);
      const manifest = readFileSync(path.join(root, 'dotnet-tools.json'), 'utf8');
      assert.deepEqual(duplicateKeys(manifest), []);
      assert.deepEqual(Object.keys(JSON.parse(manifest).tools), ['coverlet.console']);
    },
    'groups at their targets pass, without generated code'() {
      const { status, text } = check('pass', 'pass', {});
      assert.equal(status, 0, text);
      assert.match(text, /request lifecycle: 90\.00% \(27\/30\), target 90%, gate 90%/);
      assert.match(text, /C# SDK core and recovery: 85\.00% \(17\/20\)/);
      assert.match(text, /TypeScript SDK core and recovery: 85\.00% \(17\/20\)/);
      assert.match(text, /Application services: 80\.00% \(8\/10\)/);
      assert.doesNotMatch(text, /Open shortfalls/);
    },
    'a group below its target fails'() {
      const { status, text } = check('fail', 'fail', {});
      assert.equal(status, 1, text);
      assert.equal(text.match(/^FAIL /gm)?.length, 4, text);
    },
    'one failing group fails the run'() {
      assert.equal(check('pass', 'fail', {}).status, 1);
    },
    'a recorded shortfall gates at its floor and is not described as met'() {
      const floors = { core: 86, csharpSdk: 80, typescriptSdk: 80, application: 70 };
      const { status, text } = check('fail', 'fail', floors);
      assert.equal(status, 0, text);
      assert.match(text, /SHORTFALL {2}Domain.*86\.66%.*target 90%, gate 86%/);
      assert.match(text, /Open shortfalls:\n- Domain.*\(NOT met\)/);
      assert.doesNotMatch(text, /^met /m);
    },
    'a group below its recorded floor fails'() {
      const floors = { core: 87, csharpSdk: 80, typescriptSdk: 80, application: 70 };
      assert.equal(check('fail', 'fail', floors).status, 1);
    },
    'a group that meets its target gates at the target'() {
      const { status, text } = check('pass', 'pass', { core: 50 });
      assert.equal(status, 0, text);
      assert.match(text, /request lifecycle.*gate 90%/);
    },
    'a group without data fails'() {
      const empty = path.join(work, 'empty.cobertura.xml');
      writeFileSync(empty, '<coverage />');
      const { status, text } = check(empty, 'pass', {});
      assert.equal(status, 1, text);
      assert.match(text, /holds no branches/);
    },
    'a floor at or above the target is refused'() {
      assert.equal(check('pass', 'pass', { core: 90 }).status, 1);
    },
  };
  let failures = 0;
  try {
    for (const [name, body] of Object.entries(cases)) {
      try {
        body();
        console.log(`ok    ${name}`);
      } catch (error) {
        failures += 1;
        console.log(`FAIL  ${name}\n${error.message}`);
      }
    }
  } finally {
    rmSync(work, { recursive: true, force: true });
  }
  console.log(failures === 0 ? 'Self-test passed.' : `Self-test FAILED (${failures}).`);
  return failures === 0;
}

function main() {
  const { values } = parseArgs({
    options: {
      'self-test': { type: 'boolean' },
      cobertura: { type: 'string' },
      vitest: { type: 'string' },
      gates: { type: 'string' },
    },
  });
  if (values['self-test']) return selfTest();
  const shortfalls = readGates(values.gates ?? gatesFile);
  let { cobertura, vitest } = values;
  if (!cobertura || !vitest) {
    assert.ok(!cobertura && !vitest, '--cobertura and --vitest go together.');
    rmSync(output, { recursive: true, force: true });
    mkdirSync(output, { recursive: true });
    cobertura = measureDotnet();
    vitest = measureTypeScript();
  }
  return gate(
    {
      dotnet: readCobertura(readFileSync(cobertura, 'utf8')),
      typescript: readVitest(readFileSync(vitest, 'utf8')),
    },
    shortfalls,
  );
}

try {
  process.exitCode = main() ? 0 : 1;
} catch (error) {
  console.error(`coverage: ${error.message}`);
  process.exitCode = 1;
}
