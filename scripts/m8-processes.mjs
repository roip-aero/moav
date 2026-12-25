// The processes of the M8 walkthrough: builds, the gateway, the reference BFF and its downstream consumers. Everything
// started here is recorded and killed by killAll, which also runs when the script exits.
/* global fetch, AbortController, AbortSignal, TextDecoderStream */
import assert from 'node:assert/strict';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath, URL } from 'node:url';
import { killTree, runProcess, start } from './m6-package-probes/process.mjs';

export const root = fileURLToPath(new URL('..', import.meta.url));

const TIMEOUT_MS = 60_000;

const inherited =
  /^(ASPNETCORE_|DOTNET_URLS|DOTNET_ENVIRONMENT|URLS$|ALLOWEDHOSTS|PROVIDER__|HISTORY__|REQUESTS__|INGESTION__|BFF__|LOGGING__|OTEL_)/i;

/** The caller's environment without anything that could reconfigure a host started here. */
const environment = {
  ...Object.fromEntries(Object.entries(process.env).filter(([name]) => !inherited.test(name))),
  DOTNET_NOLOGO: '1',
  DOTNET_CLI_TELEMETRY_OPTOUT: '1',
  // No build server may outlive the run.
  DOTNET_CLI_USE_MSBUILD_SERVER: '0',
  MSBUILDDISABLENODEREUSE: '1',
  UseSharedCompilation: 'false',
};

const spawned = new Set();
const services = new Set();

export function killAll() {
  // A build's process ID is only killed while the build runs; see build().
  for (const pid of spawned) killTree(pid);
  for (const service of services) if (!service.exited) killTree(service.pid);
}

/** Polls until `probe` returns something truthy, and returns it. */
export async function until(what, probe, timeoutMs = TIMEOUT_MS) {
  const deadline = Date.now() + timeoutMs;
  let last;
  while (Date.now() < deadline) {
    try {
      const result = await probe();
      if (result) return result;
      last = undefined;
    } catch (error) {
      if (error.fatal) throw error;
      last = error;
    }
    await delay(100);
  }
  throw new Error(`Timed out waiting for ${what}.${last ? ` Last failure: ${last.message}` : ''}`);
}

/** Builds the gateway, the BFF and the SDK the script itself imports. */
export async function build() {
  const run = async (name, command, args) => {
    const running = new Set();
    const done = runProcess(name, command, args, { cwd: root, env: environment, timeoutMs: 420_000, spawned: running });
    for (const pid of running) spawned.add(pid);
    try {
      await done;
    } finally {
      for (const pid of running) spawned.delete(pid);
    }
  };
  for (const project of [
    'src/Moav.Gateway/Moav.Gateway.csproj',
    'examples/Moav.Examples.Bff/Moav.Examples.Bff.csproj',
  ]) {
    await run(`build ${project}`, 'dotnet', ['build', project, '-c', 'Release']);
  }
  const tsc = join(root, 'node_modules', 'typescript', 'bin', 'tsc');
  await run('build @moav/client', process.execPath, [tsc, '-p', 'packages/client/tsconfig.build.json']);
}

/** A long-running .NET host that reports the loopback address it listens on. */
async function startHost(name, assembly, args, { cwd, env }) {
  const { child, output } = start('dotnet', [assembly, ...args], { cwd, env: { ...environment, ...env } });
  const service = { pid: child.pid, exited: false };
  services.add(service);
  const closed = new Promise((done) => {
    child.once('close', done);
    child.once('error', done);
  }).then(() => (service.exited = true));
  const tail = () => `${output.stdout.slice(-4000)}\n${output.stderr.slice(-2000)}`;
  const stop = async () => {
    if (!service.exited) killTree(child.pid);
    await Promise.race([closed, delay(15_000, undefined, { ref: false })]);
    assert.ok(service.exited, `${name} did not stop.`);
  };

  try {
    const url = await until(`${name} to listen`, () => {
      if (service.exited) throw Object.assign(new Error(`${name} exited.\n${tail()}`), { fatal: true });
      // The trailing whitespace keeps a partly received line from matching.
      return /Now listening on: (http:\/\/127\.0\.0\.1:\d+)\s/.exec(output.stdout)?.[1];
    });
    return { url, stop, tail };
  } catch (error) {
    await stop();
    throw error;
  }
}

/** The gateway of one provider type, recording into `directory`. Port 0 lets it choose. */
export async function startGateway(type, directory, port = 0) {
  const project = join(root, 'src', 'Moav.Gateway');
  const gateway = await startHost(
    `the ${type} gateway`,
    join(project, 'bin', 'Release', 'net10.0', 'Moav.Gateway.dll'),
    [],
    {
      cwd: project,
      env: {
        ASPNETCORE_URLS: `http://127.0.0.1:${port}`,
        ASPNETCORE_ENVIRONMENT: 'Production',
        Provider__Type: type,
        Provider__Seed: '17',
        Provider__IntervalMs: '200',
        History__Enabled: 'true',
        History__Path: join(directory, 'history.sqlite'),
        Requests__Path: join(directory, 'requests.db'),
        // Standalone A offers its simulation controls with the dataset the combined adapter runs.
        ...(type === 'SyntheticUavA' ? { Provider__Dataset: 'Simulation' } : {}),
      },
    },
  );
  try {
    await until(`the ${type} gateway to be ready`, async () => {
      const response = await fetch(`${gateway.url}/health/ready`, { signal: AbortSignal.timeout(2_000) });
      await response.body?.cancel();
      return response.status === 200;
    });
    return gateway;
  } catch (error) {
    await gateway.stop();
    throw new Error(`${error.message}\n${gateway.tail()}`, { cause: error });
  }
}

/** The reference BFF with its own directory and database, using one gateway. */
export async function startBff(directory, gatewayUrl) {
  const assembly = join(root, 'examples/Moav.Examples.Bff/bin/Release/net10.0/Moav.Examples.Bff.dll');
  return startHost(
    'the BFF',
    assembly,
    [
      '--urls=http://127.0.0.1:0',
      '--Bff:Gateways:0:Name=primary',
      `--Bff:Gateways:0:BaseAddress=${gatewayUrl}/`,
      `--Bff:DatabasePath=${join(directory, 'bff.db')}`,
      '--Bff:CollectIntervalMs=200',
      '--Bff:RetryDelayMs=100',
    ],
    { cwd: directory, env: { ASPNETCORE_ENVIRONMENT: 'Production' } },
  );
}

export async function getJson(url) {
  const response = await fetch(url, { signal: AbortSignal.timeout(10_000) });
  assert.equal(response.status, 200, `GET ${url} answered ${response.status}`);
  return response.json();
}

/** One downstream consumer of the BFF. It reads its server-sent events until closed. */
export async function consumer(bffUrl, streams) {
  const abort = new AbortController();
  const query = streams.map((stream) => `stream=${encodeURIComponent(stream)}`).join('&');
  const response = await fetch(`${bffUrl}/api/gateways/primary/live?${query}`, { signal: abort.signal });
  assert.equal(response.status, 200, `the live request answered ${response.status}`);
  const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
  const readings = [];
  let ended;

  const reading = (async () => {
    let buffer = '';
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      const events = (buffer + value.replaceAll('\r', '')).split('\n\n');
      buffer = events.pop();
      for (const event of events) {
        const lines = event.split('\n');
        if (!lines.includes('event: readings')) continue;
        const data = lines.filter((line) => line.startsWith('data:')).map((line) => line.slice(5));
        readings.push(...JSON.parse(data.join('\n')).readings);
      }
    }
  })().then(
    () => (ended = 'the event stream ended'),
    (error) => (ended = error.message),
  );

  const of = (stream) => readings.filter((r) => r.stream === stream);
  return {
    of,
    /** Waits for `more` further readings of every one of the streams. */
    async more(wanted, more) {
      const before = new Map(wanted.map((stream) => [stream, of(stream).length]));
      await until(`${more} further downstream readings`, () => {
        if (ended) throw Object.assign(new Error(ended), { fatal: true });
        return wanted.every((stream) => of(stream).length >= before.get(stream) + more);
      });
    },
    async close() {
      abort.abort();
      await reading;
    },
  };
}
