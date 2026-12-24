// Runs an npm script in every workspace that defines it. Succeeds when no workspace exists yet.
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const script = process.argv[2];
if (!script) {
  console.error('usage: node scripts/workspaces.mjs <script>');
  process.exit(2);
}
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
if (script === 'test') {
  execFileSync(process.execPath, ['--test', 'scripts/m6-gate.test.mjs'], { cwd: root, stdio: 'inherit' });
}
const dirs = ['packages', 'apps']
  .filter((d) => existsSync(path.join(root, d)))
  .flatMap((d) => readdirSync(path.join(root, d)).map((n) => path.join(d, n)))
  .filter((d) => existsSync(path.join(root, d, 'package.json')));
const targets = dirs.filter(
  (d) => JSON.parse(readFileSync(path.join(root, d, 'package.json'), 'utf8')).scripts?.[script],
);
if (targets.length === 0) {
  console.log(`[workspaces] no workspace defines "${script}"`);
  process.exit(0);
}
const npm = process.platform === 'win32' ? 'npm.cmd' : 'npm';
for (const d of targets) {
  console.log(`[workspaces] ${script} in ${d}`);
  execFileSync(npm, ['run', script, '--workspace', d], {
    cwd: root,
    stdio: 'inherit',
    shell: process.platform === 'win32',
  });
}
