// Shared by compose-smoke.mjs and the Playwright tests under deploy/e2e: runs one isolated copy of deploy/compose.yaml.
/* global fetch, AbortSignal, URL */
import { execFile, execFileSync } from 'node:child_process';
import { createServer } from 'node:net';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

export const repoRoot = fileURLToPath(new URL('../', import.meta.url));
export const composeFile = fileURLToPath(new URL('../deploy/compose.yaml', import.meta.url));

const PORT_VARIABLES = ['MOAV_GATEWAY_PORT', 'MOAV_DEMO_PORT', 'MOAV_BFF_PORT', 'MOAV_BENCHMARK_PORT'];

/** Why Docker cannot be used here, or `undefined` when the engine and Compose v2 both answer. */
export function dockerProblem() {
  for (const args of [
    ['version', '--format', '{{.Server.Version}}'],
    ['compose', 'version', '--short'],
  ]) {
    try {
      execFileSync('docker', args, { stdio: ['ignore', 'pipe', 'pipe'], timeout: 60_000, windowsHide: true });
    } catch (error) {
      const detail = String(error.stderr || error.message).trim();
      return `\`docker ${args.slice(0, 2).join(' ')}\` failed: ${detail}`;
    }
  }
  return undefined;
}

/** A free loopback port for each published service, as the variables compose.yaml reads. */
export async function freePorts() {
  const servers = await Promise.all(
    PORT_VARIABLES.map(
      () =>
        new Promise((resolve, reject) => {
          const server = createServer();
          server.once('error', reject);
          server.listen(0, '127.0.0.1', () => resolve(server));
        }),
    ),
  );
  const ports = Object.fromEntries(PORT_VARIABLES.map((name, i) => [name, String(servers[i].address().port)]));
  await Promise.all(servers.map((server) => new Promise((resolve) => server.close(resolve))));
  return ports;
}

/**
 * One Compose project with its own name, ports, containers and volumes, so it never touches a developer's stack.
 * `run(...)` passes arguments to `docker compose` and resolves to its standard output.
 */
export function composeProject(name, ports) {
  const env = { ...process.env, ...ports };
  const base = ['compose', '--file', composeFile, '--project-name', name];
  const run = async (args, { timeout = 600_000 } = {}) => {
    try {
      const { stdout } = await promisify(execFile)('docker', [...base, ...args], {
        cwd: repoRoot,
        env,
        timeout,
        maxBuffer: 64 * 1024 * 1024,
        windowsHide: true,
      });
      return stdout;
    } catch (error) {
      const output = `${error.stdout ?? ''}${error.stderr ?? ''}`.trim().split('\n').slice(-60).join('\n');
      throw new Error(`docker compose ${args.join(' ')} failed.\n${output}`, { cause: error });
    }
  };
  return {
    name,
    run,
    demoUrl: `http://127.0.0.1:${ports.MOAV_DEMO_PORT}`,
    /** Builds and starts the default services, or those of `profiles` too, and waits until all are healthy. */
    up: (profiles = []) =>
      run(
        [
          ...profiles.flatMap((profile) => ['--profile', profile]),
          'up',
          '--detach',
          '--build',
          '--wait',
          '--wait-timeout',
          '300',
        ],
        { timeout: 1_800_000 },
      ),
    /** Removes the containers, networks, volumes and images this project created. */
    down: () => run(['--profile', '*', 'down', '--volumes', '--remove-orphans', '--rmi', 'local']),
  };
}

/** Polls `read` until it returns a value other than `undefined`; errors are retried until the deadline. */
export async function waitFor(what, read, timeoutMs = 120_000) {
  const deadline = Date.now() + timeoutMs;
  let last;
  do {
    try {
      const value = await read();
      if (value !== undefined) return value;
      last = 'not there yet';
    } catch (error) {
      last = error.message;
    }
    await delay(500);
  } while (Date.now() < deadline);
  throw new Error(`${what} did not happen within ${timeoutMs} ms (last: ${last}).`);
}

/** A JSON request; anything but a 2xx answer is an error. */
export async function json(url, body) {
  const response = await fetch(url, {
    method: body === undefined ? 'GET' : 'POST',
    headers: body === undefined ? {} : { 'content-type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
    signal: AbortSignal.timeout(10_000),
  });
  const text = await response.text();
  if (!response.ok) throw new Error(`${url} answered ${response.status}: ${text.slice(0, 500)}`);
  return JSON.parse(text);
}
