// Runs a SyntheticUavA gateway with temporary storage for the examples. Build the gateway first:
//   dotnet build src/Moav.Gateway/Moav.Gateway.csproj -c Release
// Usage: node scripts/m6-example-host.mjs [--port 5080]     (Ctrl+C stops it and removes the storage)
/* global fetch, AbortSignal */
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath, pathToFileURL, URL } from 'node:url';
import { parseArgs } from 'node:util';
import { killTree, start } from './m6-package-probes/process.mjs';

const root = fileURLToPath(new URL('..', import.meta.url));
const fixtures = join(root, 'contracts', 'fixtures', 'm6-examples');
const gatewayDir = join(root, 'src', 'Moav.Gateway', 'bin', 'Release', 'net10.0');

const freePort = () =>
  new Promise((done, fail) => {
    const server = createServer();
    server.once('error', fail);
    server.listen(0, '127.0.0.1', () => {
      const { port } = server.address();
      server.close(() => done(port));
    });
  });

/** Starts the gateway, storing its databases in `dir`, and resolves once it reports ready. */
export async function startGateway({ dir, port, spawned, timeoutMs = 60_000 }) {
  const assembly = join(gatewayDir, 'Moav.Gateway.dll');
  if (!existsSync(assembly)) throw new Error(`Build the gateway first: ${assembly} does not exist.`);
  const { seed, intervalMs } = JSON.parse(readFileSync(join(fixtures, 'expected.json'), 'utf8'));
  mkdirSync(dir, { recursive: true });
  const url = `http://127.0.0.1:${port ?? (await freePort())}`;
  const inherited = /^(ASPNETCORE_|Provider__|History__|Requests__|Ingestion__|OTEL_)/i;
  const env = Object.fromEntries(Object.entries(process.env).filter(([name]) => !inherited.test(name)));
  const { child, output } = start(
    'dotnet',
    [
      assembly,
      `--urls=${url}`,
      '--Provider:Type=SyntheticUavA',
      `--Provider:Seed=${seed}`,
      `--Provider:IntervalMs=${intervalMs}`,
      `--Provider:CatalogPath=${join(fixtures, 'catalog.json')}`,
      '--History:Enabled=true',
      `--History:Path=${join(dir, 'history.db')}`,
      `--Requests:Path=${join(dir, 'requests.db')}`,
    ],
    { cwd: gatewayDir, env, spawned },
  );
  let exited = false;
  const closed = new Promise((done) => {
    child.once('close', done);
    child.once('error', done);
  }).then(() => (exited = true));
  const stop = async () => {
    if (!exited) killTree(child.pid);
    await Promise.race([closed, delay(10_000, undefined, { ref: false })]);
    if (!exited) throw new Error('The gateway did not stop.');
  };

  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline && !exited) {
    try {
      const response = await fetch(`${url}/health/ready`, { signal: AbortSignal.timeout(2000) });
      await response.arrayBuffer();
      if (response.ok) return { url, stop, output };
    } catch {
      // Not listening yet.
    }
    await delay(200);
  }
  await stop();
  throw new Error(`The gateway was not ready in time.\n${output.stdout.slice(-4000)}${output.stderr.slice(-4000)}`);
}

async function main() {
  const { values } = parseArgs({ options: { port: { type: 'string' } } });
  const dir = mkdtempSync(join(tmpdir(), 'moav-example-host-'));
  let gateway;
  try {
    gateway = await startGateway({ dir, port: values.port ? Number(values.port) : 5080 });
    console.log(`Gateway ready at ${gateway.url}. Press Ctrl+C to stop.`);
    await new Promise((done) => {
      // The timer keeps the process alive until a signal arrives.
      const keepAlive = globalThis.setInterval(() => {}, 60_000);
      for (const name of ['SIGINT', 'SIGTERM']) {
        process.once(name, () => {
          globalThis.clearInterval(keepAlive);
          done();
        });
      }
    });
  } finally {
    await gateway?.stop();
    rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  main().catch((error) => {
    console.error(error.message);
    process.exitCode = 1;
  });
}
