// Run with: node --test scripts/m6-package-probes/
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { findLeaks, killTree, listProcesses, runProcess } from './process.mjs';

const script = (code) => [process.execPath, ['--eval', code]];

test('returns the output of a successful process', async () => {
  const [command, args] = script('process.stdout.write("out"); process.stderr.write("err")');
  const result = await runProcess('ok', command, args, { timeoutMs: 30_000 });
  assert.equal(result.stdout, 'out');
  assert.equal(result.stderr, 'err');
});

test('rejects a nonzero exit and a timeout', async () => {
  const [command, failing] = script('process.exit(3)');
  await assert.rejects(runProcess('bad', command, failing, { timeoutMs: 30_000 }), /bad exited with code 3/);
  const [, hanging] = script('setInterval(() => {}, 1000)');
  await assert.rejects(runProcess('slow', command, hanging, { timeoutMs: 500 }), /slow timed out after 500 ms/);
});

test('reports a process left behind by a finished child', async () => {
  const since = Date.now();
  const spawned = new Set();
  const [command, args] = script(
    `const c = require('node:child_process').spawn(process.execPath, ['--eval', 'setInterval(() => {}, 1000)'],
       { detached: true, stdio: 'ignore' }); c.unref(); process.stdout.write(String(c.pid));`,
  );
  const { stdout } = await runProcess('parent', command, args, { timeoutMs: 30_000, spawned });
  const orphan = Number(stdout);
  try {
    const { processes, listerPid } = await listProcesses();
    const leaks = findLeaks(processes, { spawned, since, marker: 'no-such-marker', ignore: [listerPid] });
    assert.ok(
      leaks.some((leak) => leak.pid === orphan),
      'the orphan must be reported',
    );
  } finally {
    killTree(orphan);
  }
});

test('leak detection follows markers and descendants and ignores unrelated processes', () => {
  const processes = [
    { pid: 10, ppid: 1, name: 'dotnet', command: 'dotnet run --History:Path=/tmp/owned-1/h.db', startedAt: 200_000 },
    { pid: 11, ppid: 99, name: 'node', command: 'node orphan', startedAt: 200_000 },
    { pid: 12, ppid: 11, name: 'node', command: 'node grandchild', startedAt: 200_000 },
    { pid: 13, ppid: 99, name: 'node', command: 'older than this run', startedAt: 50_000 },
    { pid: 14, ppid: 1, name: 'node', command: 'unrelated', startedAt: 200_000 },
    { pid: 15, ppid: 99, name: 'conhost.exe', command: 'conhost', startedAt: 200_000 },
  ];
  const leaks = findLeaks(processes, { spawned: new Set([99]), since: 100_000, marker: 'owned-1', ignore: [] });
  assert.deepEqual(
    leaks.map((leak) => leak.pid),
    [10, 11, 12],
  );
});
