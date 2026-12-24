// Child processes with timeouts, process-tree termination and leak detection.
import { execFile, execFileSync, spawn } from 'node:child_process';
import { clearTimeout, setTimeout } from 'node:timers';

/** Kills a process and, where the platform can still find them, its descendants. */
export function killTree(pid) {
  if (pid === undefined) return;
  try {
    if (process.platform === 'win32') {
      execFileSync('taskkill', ['/pid', String(pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true });
    } else {
      try {
        process.kill(-pid, 'SIGKILL');
      } catch {
        process.kill(pid, 'SIGKILL');
      }
    }
  } catch {
    // Already gone.
  }
}

/** Starts a child in its own process group and records its ID for leak detection. */
export function start(command, args, { cwd, env, spawned } = {}) {
  const child = spawn(command, args, {
    cwd,
    env: env ?? process.env,
    stdio: ['ignore', 'pipe', 'pipe'],
    detached: process.platform !== 'win32',
    windowsHide: true,
  });
  if (child.pid !== undefined) spawned?.add(child.pid);
  const output = { stdout: '', stderr: '' };
  child.stdout.setEncoding('utf8').on('data', (chunk) => (output.stdout += chunk));
  child.stderr.setEncoding('utf8').on('data', (chunk) => (output.stderr += chunk));
  return { child, output };
}

/** Runs a process to completion. Rejects on a nonzero exit, a timeout or output streams held open after exit. */
export function runProcess(name, command, args, { timeoutMs, cwd, env, spawned }) {
  return new Promise((resolve, reject) => {
    const { child, output } = start(command, args, { cwd, env, spawned });
    let closeTimer;
    let settled = false;
    const finish = (problem) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      clearTimeout(closeTimer);
      if (!problem) return resolve(output);
      killTree(child.pid);
      child.stdout.destroy();
      child.stderr.destroy();
      const tail = `${output.stdout.slice(-3000)}\n${output.stderr.slice(-3000)}`;
      reject(new Error(`${name} ${problem}\n${tail}`));
    };
    const timer = setTimeout(() => finish(`timed out after ${timeoutMs} ms`), timeoutMs);
    child.once('error', (error) => finish(`did not start: ${error.message}`));
    child.once('exit', () => {
      closeTimer = setTimeout(() => finish('left a process holding its output streams'), 10_000);
    });
    child.once('close', (code, signal) => finish(code === 0 ? undefined : `exited with code ${code ?? signal}`));
  });
}

/** Every process on the machine, plus the ID of the process used to list them. */
export function listProcesses() {
  const windows = process.platform === 'win32';
  const [command, args] = windows
    ? [
        'powershell.exe',
        [
          '-NoProfile',
          '-NonInteractive',
          '-Command',
          'Get-CimInstance Win32_Process | ForEach-Object { [pscustomobject]@{ pid = $_.ProcessId; ' +
            'ppid = $_.ParentProcessId; name = $_.Name; command = $_.CommandLine; ' +
            'startedAt = if ($_.CreationDate) { ([DateTimeOffset]$_.CreationDate).ToUnixTimeMilliseconds() } ' +
            'else { 0 } } } | ConvertTo-Json -Compress',
        ],
      ]
    : ['ps', ['-eo', 'pid=,ppid=,etimes=,comm=,args=']];
  return new Promise((resolve, reject) => {
    const options = { maxBuffer: 64 * 1024 * 1024, timeout: 60_000, windowsHide: true };
    const lister = execFile(command, args, options, (error, stdout) => {
      if (error) return reject(new Error(`Cannot list processes: ${error.message}`));
      if (windows) return resolve({ processes: JSON.parse(stdout), listerPid: lister.pid });
      const processes = stdout.split('\n').flatMap((line) => {
        const match = /^\s*(\d+)\s+(\d+)\s+(\d+)\s+(\S+)\s+(.*)$/.exec(line);
        if (!match) return [];
        const [, pid, ppid, elapsed, name, text] = match;
        const startedAt = Date.now() - Number(elapsed) * 1000;
        return [{ pid: Number(pid), ppid: Number(ppid), name, command: text, startedAt }];
      });
      resolve({ processes, listerPid: lister.pid });
    });
  });
}

/**
 * Processes that outlived the run: those naming the owned directory, and children (transitively) of processes the run
 * spawned. The start time check keeps a reused process ID from blaming an older, unrelated process.
 */
export function findLeaks(processes, { spawned, since, marker, ignore }) {
  // `ps` reports whole seconds, so allow that much slack.
  const candidates = processes.filter(
    (p) =>
      p.startedAt >= since - 1500 &&
      p.pid !== process.pid &&
      !ignore.includes(p.pid) &&
      !/^conhost(\.exe)?$/i.test(p.name ?? ''),
  );
  const leaked = new Set(
    candidates
      .filter((p) => p.command?.includes(marker) || spawned.has(p.ppid) || spawned.has(p.pid))
      .map((p) => p.pid),
  );
  for (let added = true; added;) {
    added = false;
    for (const p of candidates) {
      if (!leaked.has(p.pid) && leaked.has(p.ppid)) {
        leaked.add(p.pid);
        added = true;
      }
    }
  }
  return candidates.filter((p) => leaked.has(p.pid));
}
