import { writeFileSync, existsSync, readFileSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { execFileSync, spawn } from 'node:child_process';
import type { ChildProcess } from 'node:child_process';
import { fileURLToPath } from 'node:url';

/** Repository root (packages/client/test/helpers → ../../../..). */
export const repoRoot = fileURLToPath(new URL('../../../../', import.meta.url));

export interface GatewayProcess {
  readonly baseUrl: string;
  /** Kills the process tree that `startGateway` started. Idempotent. */
  stop(): Promise<void>;
  /** Captured stdout/stderr, for diagnostics. */
  output(): string;
  invocations(): string[];
}

const LISTENING = /Now listening on:\s*(http:\/\/127\.0\.0\.1:\d+)/;

/**
 * Starts the real gateway with synthetic provider A on an ephemeral loopback port and waits for `/health/ready`.
 * Only the started process tree is ever killed; a process-exit hook kills it if the test run ends abruptly.
 */
export async function startGateway(
  timeoutMs = 90_000,
  operations = false,
  environment: Record<string, string> = {},
): Promise<GatewayProcess> {
  const directory = mkdtempSync(join(tmpdir(), 'moav-test-'));
  const log = join(directory, 'invocations');
  const invocations = () => (existsSync(log) ? readFileSync(log, 'utf8').trim().split(/\r?\n/u) : []);
  const child = spawn(
    'dotnet',
    operations
      ? [
          'test',
          '--project',
          'tests/Moav.Client.Tests/Moav.Client.Tests.csproj',
          '-c',
          'Release',
          '--filter-method',
          'Moav.Client.Tests.RequestTests.ServeTypeScriptReplayTest',
        ]
      : ['run', '--project', 'src/Moav.Gateway/Moav.Gateway.csproj', '-c', 'Release', '--no-launch-profile'],
    {
      cwd: repoRoot,
      env: {
        ...process.env,
        ASPNETCORE_URLS: 'http://127.0.0.1:0',
        ASPNETCORE_ENVIRONMENT: 'Production',
        Provider__Type: 'SyntheticUavA',
        Requests__Path: join(directory, 'requests.db'),
        ...(operations ? { MOAV_REPLAY_DIRECTORY: directory } : {}),
        History__Enabled: 'true',
        History__Path: join(directory, 'test.sqlite'),
        Provider__IntervalMs: '100',
        DOTNET_CLI_TELEMETRY_OPTOUT: '1',
        DOTNET_NOLOGO: '1',
        ...environment,
      },
      stdio: ['ignore', 'pipe', 'pipe'],
      detached: process.platform !== 'win32',
      windowsHide: true,
    },
  );
  let output = '';
  let stopped = false;
  const kill = (): void => killTree(child);
  const onExit = (): void => kill();
  process.once('exit', onExit);

  const stop = async (): Promise<void> => {
    if (stopped) {
      return;
    }
    stopped = true;
    process.removeListener('exit', onExit);
    if (child.exitCode === null && child.signalCode === null) {
      const exited = new Promise<void>((resolve) => child.once('exit', () => resolve()));
      if (operations && existsSync(join(directory, 'address'))) {
        writeFileSync(join(directory, 'stop'), '');
        await Promise.race([exited, new Promise((resolve) => setTimeout(resolve, 5000))]);
      }
      kill();
      await Promise.race([exited, new Promise((resolve) => setTimeout(resolve, 10_000))]);
    }
    rmSync(directory, { recursive: true, force: true, maxRetries: 5 });
  };

  try {
    const baseUrl = await new Promise<string>((resolve, reject) => {
      const address = join(directory, 'address');
      const poll = operations
        ? setInterval(() => {
            if (!existsSync(address)) return;
            const url = readFileSync(address, 'utf8').trim().replace(/\/$/u, '');
            if (!url) return;
            clearInterval(poll);
            clearTimeout(timer);
            resolve(url);
          }, 100)
        : undefined;
      const timer = setTimeout(() => {
        clearInterval(poll);
        reject(new Error(`Gateway did not report its URL within ${timeoutMs} ms. ${output}`));
      }, timeoutMs);
      const onData = (chunk: Buffer): void => {
        output += chunk.toString('utf8');
        const match = LISTENING.exec(output);
        if (!operations && match?.[1]) {
          clearTimeout(timer);
          resolve(match[1]);
        }
      };
      child.stdout?.on('data', onData);
      child.stderr?.on('data', onData);
      child.once('error', (error) => {
        clearInterval(poll);
        clearTimeout(timer);
        reject(error);
      });
      child.once('exit', (code) => {
        clearInterval(poll);
        clearTimeout(timer);
        reject(new Error(`Gateway exited early with code ${String(code)}.\n${output}`));
      });
    });
    await waitReady(baseUrl, timeoutMs);
    return { baseUrl, stop, invocations, output: () => output };
  } catch (error) {
    await stop();
    throw error;
  }
}

async function waitReady(baseUrl: string, timeoutMs: number): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  let last = '';
  while (Date.now() < deadline) {
    try {
      const response = await fetch(`${baseUrl}/health/ready`, { signal: AbortSignal.timeout(2_000) });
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
  throw new Error(`Gateway was not ready within ${timeoutMs} ms (last: ${last}).`);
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
