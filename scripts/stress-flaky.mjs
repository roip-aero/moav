// Runs the three formerly load-sensitive tests repeatedly while every core is busy (TST-02).
// Usage: node scripts/stress-flaky.mjs --runs 10
import { spawn, spawnSync } from 'node:child_process';
import { availableParallelism } from 'node:os';
import { clearTimeout, setTimeout } from 'node:timers';
import { fileURLToPath, URL } from 'node:url';
import { parseArgs } from 'node:util';

const root = fileURLToPath(new URL('../', import.meta.url));
const runTimeoutMs = 10 * 60_000;

const gateway = 'tests/Moav.Gateway.Tests/Moav.Gateway.Tests.csproj';
const client = 'tests/Moav.Client.Tests/Moav.Client.Tests.csproj';
const scripted = 'Moav.Gateway.Tests.ScriptedProviderTests';
const tests = [
  {
    name: 'shutdown timing',
    project: gateway,
    methods: [
      `${scripted}.Immediate_start_then_stop_completes_far_below_the_shutdown_deadline`,
      `${scripted}.Stop_right_after_readiness_completes_far_below_the_shutdown_deadline`,
    ],
  },
  {
    name: 'request parity',
    project: client,
    methods: ['Moav.Client.Tests.Requests.Parity.RequestParityTests.SharedOutcomesAcrossIndependentClients'],
  },
  {
    name: 'request metrics',
    project: gateway,
    methods: [
      'Moav.Gateway.Tests.Requests.Subscriptions.RequestSubscriptionTests.MetricsDistinguishRequestOutcomesWithoutHighCardinalityLabels',
    ],
  },
];

const { values } = parseArgs({ options: { runs: { type: 'string', default: '10' } } });
const runs = Number(values.runs);
if (!Number.isInteger(runs) || runs < 1) {
  console.error('--runs must be a positive integer.');
  process.exit(2);
}

const load = [];
let running;

/** Kills a test run including the processes it started. */
function killTree(child) {
  if (child.exitCode !== null || child.signalCode !== null || child.pid === undefined) return;
  if (process.platform === 'win32') {
    spawnSync('taskkill', ['/pid', String(child.pid), '/T', '/F'], { stdio: 'ignore' });
  } else {
    try {
      process.kill(-child.pid, 'SIGKILL');
    } catch {
      // Already gone.
    }
  }
}

function cleanUp() {
  if (running) killTree(running);
  for (const child of load.splice(0)) child.kill('SIGKILL');
}

process.on('exit', cleanUp);
for (const signal of ['SIGINT', 'SIGTERM', 'SIGHUP']) process.on(signal, () => process.exit(130));

/** One busy process per core. Each also exits by itself when this script is killed outright. */
function startLoad() {
  const busy = `for (;;) {
    for (let i = 0; i < 1e8; i++);
    try { process.kill(${process.pid}, 0); } catch { process.exit(); }
  }`;
  for (let i = 0; i < availableParallelism(); i++) {
    load.push(spawn(process.execPath, ['-e', busy], { stdio: 'ignore' }));
  }
}

function dotnet(args) {
  return new Promise((resolve) => {
    let output = '';
    const child = spawn('dotnet', args, {
      cwd: root,
      detached: process.platform !== 'win32',
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    running = child;
    const collect = (chunk) => {
      output += chunk;
    };
    child.stdout.on('data', collect);
    child.stderr.on('data', collect);
    const timer = setTimeout(() => {
      output += `\nTimed out after ${runTimeoutMs} ms.`;
      killTree(child);
    }, runTimeoutMs);
    const done = (code) => {
      clearTimeout(timer);
      running = undefined;
      resolve({ passed: code === 0, output });
    };
    child.on('error', (error) => {
      output += error.message;
      done(1);
    });
    child.on('close', done);
  });
}

// Built before the load starts: only the tests are under stress.
for (const project of new Set(tests.map((test) => test.project))) {
  const build = await dotnet(['build', project, '-c', 'Release']);
  if (!build.passed) {
    console.error(build.output);
    process.exit(1);
  }
}

startLoad();
console.log(`${load.length} load processes; ${runs} runs of each test.`);

const results = tests.map((test) => ({ ...test, passed: 0, failed: 0 }));
for (let run = 1; run <= runs; run++) {
  for (const test of results) {
    const { passed, output } = await dotnet([
      'test',
      '--project',
      test.project,
      '-c',
      'Release',
      '--no-build',
      '--minimum-expected-tests',
      String(test.methods.length),
      '--filter-method',
      ...test.methods,
    ]);
    test[passed ? 'passed' : 'failed']++;
    console.log(`run ${run}/${runs} ${test.name}: ${passed ? 'passed' : 'FAILED'}`);
    if (!passed) console.log(output.slice(-6000));
  }
}

for (const test of results) {
  console.log(`${test.name}: ${test.passed} passed, ${test.failed} failed`);
}
const passed = results.reduce((sum, test) => sum + test.passed, 0);
console.log(`${passed} of ${runs * results.length} passed`);
process.exit(passed === runs * results.length ? 0 : 1);
