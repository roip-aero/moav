import { execFileSync } from 'node:child_process';
import { GATEWAY_PROJECT, repoRoot } from './processes';

/** Builds the gateway once, so that stacks start faster and no two of them build at the same time. */
export default function globalSetup(): void {
  try {
    execFileSync('dotnet', ['build', GATEWAY_PROJECT, '-c', 'Release', '--nologo', '-v', 'quiet'], {
      cwd: repoRoot,
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'pipe'],
      windowsHide: true,
      env: {
        ...process.env,
        DOTNET_CLI_TELEMETRY_OPTOUT: '1',
        // Build nodes and the compiler server would outlive the run.
        MSBUILDDISABLENODEREUSE: '1',
        UseSharedCompilation: 'false',
      },
    });
  } catch (error) {
    throw new Error(`The gateway does not build.\n${String((error as { stdout?: unknown }).stdout ?? '')}`, {
      cause: error,
    });
  }
}
