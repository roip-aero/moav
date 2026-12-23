import { execFileSync, spawn } from 'node:child_process';
import type { ChildProcess } from 'node:child_process';
import { createRequire } from 'node:module';
import { createServer } from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

/** Repository root (apps/demo/e2e → ../../..). */
export const repoRoot = fileURLToPath(new URL('../../../', import.meta.url));
/** The demo application directory. */
export const appRoot = fileURLToPath(new URL('../', import.meta.url));

/** A process tree started by this suite. Only these trees are ever killed. */
export interface OwnedProcess {
  readonly url: string;
  readonly pid: number | undefined;
  /** Kills the process tree. Idempotent. */
  stop(): Promise<void>;
  output(): string;
}

const GATEWAY_LISTENING = /Now listening on:\s*(http:\/\/127\.0\.0\.1:\d+)/;

/**
 * Starts the real gateway with synthetic provider A on an ephemeral loopback port and waits for `/health/ready`
 * (same command as the SDK integration tests).
 */
export async function startGateway(catalogPath?: string, timeoutMs = 120_000): Promise<OwnedProcess> {
  const child = spawn(
    'dotnet',
    ['run', '--project', 'src/Moav.Gateway/Moav.Gateway.csproj', '-c', 'Release', '--no-launch-profile'],
    {
      cwd: repoRoot,
      env: {
        ...process.env,
        ASPNETCORE_URLS: 'http://127.0.0.1:0',
        ASPNETCORE_ENVIRONMENT: 'Production',
        Provider__Type: 'SyntheticUavA',
        Provider__CatalogPath: catalogPath,
        Provider__IntervalMs: '200',
        DOTNET_CLI_TELEMETRY_OPTOUT: '1',
        DOTNET_NOLOGO: '1',
        // Build nodes and the compiler server would outlive the killed tree; keep every process inside it.
        MSBUILDDISABLENODEREUSE: '1',
        UseSharedCompilation: 'false',
      },
      stdio: ['ignore', 'pipe', 'pipe'],
      detached: process.platform !== 'win32',
      windowsHide: true,
    },
  );
  const owned = own(child);
  try {
    const url = await owned.waitFor(GATEWAY_LISTENING, timeoutMs, 'Gateway');
    await waitForHttp(`${url}/health/ready`, timeoutMs);
    return owned.as(url);
  } catch (error) {
    await owned.stop();
    throw new Error(`${error instanceof Error ? error.message : String(error)}\n${owned.output()}`, { cause: error });
  }
}

/**
 * Starts the application server on a free loopback port, proxying `/api` and `/hubs` to `gatewayUrl`: `vite preview`
 * of the built application by default (run `vite build` first; the `test:e2e` script does it), or the Vite dev server
 * when `MOAV_E2E_SERVER=dev`.
 */
export async function startAppServer(gatewayUrl: string, timeoutMs = 60_000): Promise<OwnedProcess> {
  const command = process.env.MOAV_E2E_SERVER === 'dev' ? 'dev' : 'preview';
  const port = await freePort();
  const vite = path.join(path.dirname(createRequire(import.meta.url).resolve('vite/package.json')), 'bin', 'vite.js');
  const child = spawn(
    process.execPath,
    [vite, command, '--host', '127.0.0.1', '--port', String(port), '--strictPort'],
    {
      cwd: appRoot,
      env: { ...process.env, MOAV_GATEWAY_URL: gatewayUrl, NO_COLOR: '1', FORCE_COLOR: '0' },
      stdio: ['ignore', 'pipe', 'pipe'],
      detached: process.platform !== 'win32',
      windowsHide: true,
    },
  );
  const owned = own(child);
  const url = `http://127.0.0.1:${port}`;
  try {
    await Promise.race([waitForHttp(url, timeoutMs), owned.exited()]);
    return owned.as(url);
  } catch (error) {
    await owned.stop();
    throw new Error(`${error instanceof Error ? error.message : String(error)}\n${owned.output()}`, { cause: error });
  }
}

function own(child: ChildProcess) {
  let output = '';
  let stopped = false;
  const collect = (chunk: Buffer): void => {
    output += chunk.toString('utf8');
  };
  child.stdout?.on('data', collect);
  child.stderr?.on('data', collect);
  const onExit = (): void => killTree(child);
  process.once('exit', onExit);

  const stop = async (): Promise<void> => {
    if (stopped) {
      return;
    }
    stopped = true;
    process.removeListener('exit', onExit);
    if (child.exitCode === null && child.signalCode === null) {
      const exited = new Promise<void>((resolve) => child.once('exit', () => resolve()));
      killTree(child);
      await Promise.race([exited, new Promise((resolve) => setTimeout(resolve, 10_000))]);
    }
  };

  return {
    stop,
    output: () => output,
    exited: () =>
      new Promise<never>((_, reject) => {
        child.once('exit', (code) =>
          reject(new Error(`Process ${String(child.pid)} exited with code ${String(code)}.`)),
        );
        child.once('error', reject);
      }),
    waitFor: (pattern: RegExp, timeoutMs: number, what: string) =>
      new Promise<string>((resolve, reject) => {
        const timer = setTimeout(
          () => reject(new Error(`${what} did not report its URL within ${timeoutMs} ms.`)),
          timeoutMs,
        );
        const check = (): void => {
          const match = pattern.exec(output);
          if (match?.[1]) {
            clearTimeout(timer);
            resolve(match[1]);
          }
        };
        child.stdout?.on('data', check);
        child.stderr?.on('data', check);
        child.once('error', (error) => {
          clearTimeout(timer);
          reject(error);
        });
        child.once('exit', (code) => {
          clearTimeout(timer);
          reject(new Error(`${what} exited early with code ${String(code)}.`));
        });
      }),
    as: (url: string): OwnedProcess => ({ url, pid: child.pid, stop, output: () => output }),
  };
}

async function waitForHttp(url: string, timeoutMs: number): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  let last = '';
  while (Date.now() < deadline) {
    try {
      const response = await fetch(url, { signal: AbortSignal.timeout(2_000) });
      last = `HTTP ${response.status}`;
      await response.body?.cancel();
      if (response.status === 200) {
        return;
      }
    } catch (error) {
      last = error instanceof Error ? error.message : String(error);
    }
    await new Promise((resolve) => setTimeout(resolve, 250));
  }
  throw new Error(`${url} did not answer 200 within ${timeoutMs} ms (last: ${last}).`);
}

function freePort(): Promise<number> {
  return new Promise((resolve, reject) => {
    const server = createServer();
    server.once('error', reject);
    server.listen(0, '127.0.0.1', () => {
      const address = server.address();
      server.close(() => {
        if (address && typeof address === 'object') {
          resolve(address.port);
        } else {
          reject(new Error('Could not allocate a port.'));
        }
      });
    });
  });
}

function killTree(child: ChildProcess): void {
  if (child.pid === undefined || child.exitCode !== null || child.signalCode !== null) {
    return;
  }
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
