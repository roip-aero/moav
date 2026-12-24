// Cross-SDK M4 parity runner. Starts a gateway host with isolated temporary SQLite databases, runs the C# and the
// TypeScript driver against it, normalizes what each observed and fails on any difference between them or from
// contracts/fixtures/m4-parity/expected.json. Raw outputs go to artifacts/m4-parity/.
// Usage: node scripts/m4-parity.mjs [--no-build]
/* global fetch, AbortSignal */
import { Buffer } from 'node:buffer';
import { execFileSync, spawn } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { clearTimeout, setTimeout } from 'node:timers';
import { fileURLToPath, URL } from 'node:url';
import { isDeepStrictEqual } from 'node:util';
import { inflateRawSync } from 'node:zlib';

const root = fileURLToPath(new URL('..', import.meta.url));
const artifacts = join(root, 'artifacts', 'm4-parity');
const fixtures = join(root, 'contracts', 'fixtures', 'm4-parity');
const HOST = 'tests/Moav.Gateway.Tests';
const DRIVER = 'tests/Moav.Client.Tests';

const children = new Set();

function killTree(child) {
  if (child.pid === undefined || child.exitCode !== null || child.signalCode !== null) return;
  try {
    if (process.platform === 'win32') {
      execFileSync('taskkill', ['/pid', String(child.pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true });
    } else {
      process.kill(-child.pid, 'SIGKILL');
    }
  } catch {
    // Already gone.
  }
}
const killAll = () => children.forEach(killTree);
process.on('exit', killAll);
for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => process.exit(1));

/** Starts a process whose output goes to artifacts/m4-parity/<name>.log. `done` rejects on failure or timeout. */
function start(name, command, args, { cwd = root, env = {}, timeoutMs }) {
  const child = spawn(command, args, {
    cwd,
    env: { ...process.env, DOTNET_NOLOGO: '1', DOTNET_CLI_TELEMETRY_OPTOUT: '1', ...env },
    stdio: ['ignore', 'pipe', 'pipe'],
    detached: process.platform !== 'win32',
    windowsHide: true,
  });
  children.add(child);
  let output = '';
  const append = (chunk) => (output += chunk.toString('utf8'));
  child.stdout.on('data', append);
  child.stderr.on('data', append);
  const done = new Promise((resolve, reject) => {
    const finish = (error) => {
      clearTimeout(timer);
      children.delete(child);
      writeFileSync(join(artifacts, `${name}.log`), output);
      if (error) reject(new Error(`${name} ${error}\n${output.slice(-6000)}`));
      else resolve();
    };
    const timer = setTimeout(() => {
      killTree(child);
      finish(`timed out after ${timeoutMs} ms`);
    }, timeoutMs);
    child.once('error', (error) => finish(error.message));
    child.once('close', (code) => finish(code === 0 ? undefined : `exited with code ${code}`));
  });
  done.catch(() => {});
  return { child, done };
}

const assembly = (project) => `${project}/bin/Release/net10.0/${project.split('/').at(-1)}.dll`;
const testClass = (project, name) => [assembly(project), '-class', name];

async function run() {
  rmSync(artifacts, { recursive: true, force: true });
  mkdirSync(artifacts, { recursive: true });
  if (!process.argv.includes('--no-build')) {
    for (const project of [HOST, DRIVER]) {
      const csproj = `${project}/${project.split('/').at(-1)}.csproj`;
      await start(`build-${project.split('/').at(-1)}`, 'dotnet', ['build', csproj, '-c', 'Release'], {
        timeoutMs: 300_000,
      }).done;
    }
  }

  const controlFile = join(artifacts, 'control-url.txt');
  const host = start('host', 'dotnet', testClass(HOST, 'Moav.Gateway.Tests.History.Integration.M4ParityHostTests'), {
    env: { MOAV_M4_CONTROL_FILE: controlFile },
    timeoutMs: 360_000,
  });
  const deadline = Date.now() + 60_000;
  while (!existsSync(controlFile)) {
    if (host.child.exitCode !== null) await host.done;
    if (Date.now() > deadline) throw new Error('The gateway host did not report its control URL.');
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  const control = readFileSync(controlFile, 'utf8').trim().replace(/\/$/, '');
  const env = (sdk) => ({
    MOAV_M4_CONTROL: control,
    MOAV_M4_DATASET: join(fixtures, 'dataset.json'),
    MOAV_M4_OUT: join(artifacts, `${sdk}.json`),
  });

  // One after the other, so neither competes with the other for the gateway.
  await start('driver-cs', 'dotnet', testClass(DRIVER, 'Moav.Client.Tests.M4ParityDriverTests'), {
    env: env('cs'),
    timeoutMs: 180_000,
  }).done;
  const vitest = join(root, 'node_modules', 'vitest', 'vitest.mjs');
  await start('driver-ts', process.execPath, [vitest, 'run', 'test/m4-parity.test.ts'], {
    cwd: join(root, 'packages', 'client'),
    env: env('ts'),
    timeoutMs: 210_000,
  }).done;

  await fetch(`${control}/shutdown`, { method: 'POST', signal: AbortSignal.timeout(10_000) });
  await host.done;
  compare();
}

// ---- Normalization ------------------------------------------------------------------------------------------------------

const TIMESTAMP = /^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(\.\d+)?(Z|\+00:00)$/;

/** Removes representation differences only. Values and `data` payloads keep their explicit nulls. */
function normalize(value, key, names) {
  if (typeof value === 'string') {
    const time = TIMESTAMP.exec(value);
    if (time) return `${time[1]}${(time[2] ?? '').replace(/\.?0+$/, '')}Z`;
    if (key === 'lineage') return 'lineage';
    if (key === 'nextCursor') return 'cursor';
    for (const [name, replacement] of names) value = value.replaceAll(name, replacement);
    return value;
  }
  if (Array.isArray(value)) return value.map((item) => normalize(item, key, names));
  if (value === null || typeof value !== 'object') return value;
  if (key === 'data' || key === 'value') return value;
  return Object.fromEntries(
    Object.entries(value)
      .filter(([name, item]) => item !== null || name === 'value' || name === 'average' || name.endsWith('Current'))
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([name, item]) => [name, normalize(item, name, names)]),
  );
}

/** RFC 4180 rows as objects keyed by the header. */
function parseCsv(text) {
  const rows = [];
  let row = [];
  let field = '';
  let quoted = false;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (quoted) {
      if (c !== '"') field += c;
      else if (text[i + 1] === '"') field += text[++i];
      else quoted = false;
    } else if (c === '"') quoted = true;
    else if (c === ',') {
      row.push(field);
      field = '';
    } else if (c === '\n') {
      row.push(field);
      rows.push(row);
      row = [];
      field = '';
    } else if (c !== '\r') field += c;
  }
  if (quoted || field || row.length) throw new Error('Truncated CSV.');
  const [header, ...body] = rows;
  return body.map((cells) => {
    if (cells.length !== header.length) throw new Error('Uneven CSV row.');
    return Object.fromEntries(header.map((name, i) => [name, cells[i]]));
  });
}

/** Entries of a ZIP read from its central directory: JSON parsed, NDJSON as a list of records. */
function parseZip(archive) {
  const end = archive.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
  if (end < 0) throw new Error('Incomplete ZIP.');
  const entries = {};
  let at = archive.readUInt32LE(end + 16);
  for (let index = 0; index < archive.readUInt16LE(end + 10); index++) {
    if (archive.readUInt32LE(at) !== 0x02014b50) throw new Error('Bad ZIP directory.');
    const nameLength = archive.readUInt16LE(at + 28);
    const name = archive.toString('utf8', at + 46, at + 46 + nameLength);
    const local = archive.readUInt32LE(at + 42);
    const offset = local + 30 + archive.readUInt16LE(local + 26) + archive.readUInt16LE(local + 28);
    const data = archive.subarray(offset, offset + archive.readUInt32LE(at + 20));
    const text = (archive.readUInt16LE(at + 10) === 8 ? inflateRawSync(data) : data).toString('utf8');
    entries[name] = name.endsWith('.ndjson')
      ? text
          .split('\n')
          .filter(Boolean)
          .map((line) => JSON.parse(line))
      : JSON.parse(text);
    at += 46 + nameLength + archive.readUInt16LE(at + 30) + archive.readUInt16LE(at + 32);
  }
  return entries;
}

function load(sdk) {
  const text = readFileSync(join(artifacts, `${sdk}.json`), 'utf8');
  // Gateway sessions are random per start; name them by order of appearance, which is the same for both SDKs.
  const sessions = [...new Set([...text.matchAll(/"gatewaySessionId":"([^"]+)"/g)].map((m) => m[1]))];
  const names = sessions.filter((s) => s !== 'm4-seed').map((s, i) => [s, `session-${i + 1}`]);
  const result = JSON.parse(text);
  for (const name of ['csv', 'csvFiltered']) {
    result.history[name] = parseCsv(Buffer.from(result.history[name], 'base64').toString('utf8'));
  }
  result.history.zip = parseZip(Buffer.from(result.history.zip, 'base64'));
  // The only values allowed to differ between the SDKs. Each is asserted per SDK against `sdkSpecific`, so a change
  // on either side fails the run: recovery error wording, and whether a HistoricalBackfill reconnect also exposes a
  // current-state snapshot (C# does, TypeScript does not).
  const specific = {};
  for (const [name, outcome] of Object.entries(result.delivery.unusableCheckpoint)) {
    specific[name] = outcome.diagnostic;
    delete outcome.diagnostic;
  }
  for (const name of ['historicalBackfill', 'reportBackfill']) {
    specific[`${name}.snapshotAfterReconnect`] = result.delivery.reconnect[name].snapshot ?? null;
    delete result.delivery.reconnect[name].snapshot;
  }
  const normalized = normalize(result, '', names);
  writeFileSync(join(artifacts, `${sdk}.normalized.json`), JSON.stringify(normalized, null, 1));
  return { result: normalized, specific };
}

/** Compact view of the normalized history results, so the expected file stays reviewable. */
function summarize(history) {
  const ref = (item) => item.observation.observationRef.replace('m4-ref-', '');
  const point = (item) => (item ? `${ref(item)}=${item.observation.value ?? item.observation.availability}` : '-');
  const items = (pages) => {
    const streams = {};
    for (const page of pages) {
      for (const series of page.items) {
        const key = `${series.stream.providerId}/${series.stream.signalId ?? series.stream.reportId}`;
        const into = (streams[key] ??= { previous: null, items: [] });
        if (series.previous) into.previous = ref(series.previous);
        into.items.push(...series.items.map(ref));
      }
    }
    return Object.fromEntries(
      Object.entries(streams).map(([k, v]) => [k, `${v.previous ?? '-'} | ${v.items.join(' ')}`]),
    );
  };
  const raw = [
    'source',
    'sourcePaged',
    'receivedPaged',
    'effectivePaged',
    'excludeDuplicates',
    'validMeasurements',
    'requiredFlags',
    'excludedFlags',
    'reports',
  ];
  const buckets = (pages) =>
    pages[0].items.map((series) =>
      series.buckets.map(
        (b) =>
          `${b.validCount}/${b.totalCount} avg=${b.average ?? '-'} first=${point(b.first)} last=${point(b.last)}` +
          ` min=${point(b.minimum)} max=${point(b.maximum)}`,
      ),
    );
  return {
    queries: Object.fromEntries(raw.map((name) => [name, items(history[name])])),
    pages: Object.fromEntries(raw.map((name) => [name, history[name].length])),
    missingSourceCount: history.source[0].missingSourceCount,
    buckets: buckets(history.buckets),
    validBuckets: buckets(history.validBuckets),
    transitions: history.transitions[0].items.map((series) => series.items.map(point).join(' ')),
    coverage: {
      status: history.availability.receiptCoverage.status,
      gaps: history.availability.receiptCoverage.gaps.map((g) => `${g.reason}:${g.lostCount}`),
    },
    parents: history.parents.map(
      (p) => `${p.item.report.observationRef}:${p.item.report.catalogRevision}:${p.schema.schemaId}`,
    ),
    csv: history.csv.map((r) => `${r.observationRef.replace('m4-ref-', '')}=${r.value || r.availability}`),
    csvFilteredRows: history.csvFiltered.length,
    zip: {
      entries: Object.keys(history.zip).sort(),
      complete: history.zip['manifest.json'].complete,
      revisions: [...history.zip['manifest.json'].revisions].sort(),
      signals: history.zip['signals.ndjson'].length,
      reports: history.zip['reports.ndjson'].length,
    },
  };
}

/** Paths at which two JSON values differ. */
function differences(a, b, path = '$', found = []) {
  if (found.length >= 20 || isDeepStrictEqual(a, b)) return found;
  if (a && b && typeof a === 'object' && typeof b === 'object') {
    for (const key of new Set([...Object.keys(a), ...Object.keys(b)])) {
      differences(a[key], b[key], `${path}.${key}`, found);
    }
  } else {
    found.push(`${path}: ${JSON.stringify(a)?.slice(0, 200)} <> ${JSON.stringify(b)?.slice(0, 200)}`);
  }
  return found;
}

function compare() {
  const cs = load('cs');
  const ts = load('ts');
  const expected = JSON.parse(readFileSync(join(fixtures, 'expected.json'), 'utf8'));
  const actual = {
    history: summarize(cs.result.history),
    delivery: cs.result.delivery,
    restart: cs.result.restart,
    leaks: cs.result.leaks,
  };
  writeFileSync(join(artifacts, 'actual.json'), JSON.stringify(actual, null, 2));
  const failures = [
    ...differences(cs.result, ts.result).map((d) => `C# <> TypeScript at ${d}`),
    ...differences(actual, {
      history: expected.history,
      delivery: expected.delivery,
      restart: expected.restart,
      leaks: expected.leaks,
    }).map((d) => `actual <> expected at ${d}`),
  ];
  for (const [sdk, side] of [
    ['cs', cs],
    ['ts', ts],
  ]) {
    failures.push(...differences(side.specific, expected.sdkSpecific[sdk]).map((d) => `${sdk}-specific at ${d}`));
  }
  if (failures.length) throw new Error(`M4 parity failed:\n${failures.join('\n')}`);
  process.stdout.write('M4 parity passed: C# and TypeScript agree and match the expected results.\n');
}

run().catch((error) => {
  killAll();
  process.stderr.write(`${error.message}\n`);
  process.exit(1);
});
