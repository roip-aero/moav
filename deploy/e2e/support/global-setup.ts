import { execSync } from 'node:child_process';
import buildGateway from '../../../apps/demo/e2e/support/global-setup';
import { composeProject, dockerProblem, freePorts, repoRoot } from '../../../scripts/compose-lib.mjs';

/** Starts the stack the specs run against and returns its teardown. Workers inherit the variables set here. */
export default async function globalSetup(): Promise<(() => Promise<void>) | undefined> {
  if (process.env.MOAV_E2E_STACK === 'local') {
    console.log('LOCAL STACK: the Compose files and images are NOT exercised by this run.');
    buildGateway();
    for (const workspace of ['@moav/client', '@moav/demo']) {
      execSync(`npm run build --workspace ${workspace}`, { cwd: repoRoot, stdio: 'pipe' });
    }
    return undefined;
  }

  const problem = dockerProblem();
  if (problem) {
    throw new Error(`These tests need a running Docker engine with Compose v2.\n${problem}`);
  }
  const name = `moav-e2e-${process.pid}`;
  const ports = await freePorts();
  const stack = composeProject(name, ports);
  try {
    await stack.up();
  } catch (error) {
    await stack.down().catch(() => undefined);
    throw error;
  }
  process.env.MOAV_E2E_PROJECT = name;
  process.env.MOAV_E2E_PORTS = JSON.stringify(ports);
  return async () => {
    await stack.down();
  };
}
