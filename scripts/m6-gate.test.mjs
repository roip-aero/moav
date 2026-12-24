import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { repositoryRoot } from './check-package-metadata.mjs';

test('a failed pack leaves unrelated feed artifacts intact', (t) => {
  const feed = mkdtempSync(join(tmpdir(), 'moav-feed-'));
  t.after(() => rmSync(feed, { recursive: true, force: true }));
  const other = join(feed, 'Moav.CustomProvider.0.1.0.nupkg');
  writeFileSync(other, 'synthetic');
  const result = spawnSync(process.execPath, ['scripts/pack-m6.mjs', '--output', feed], {
    cwd: repositoryRoot,
    env: { PATH: feed },
    encoding: 'utf8',
  });
  assert.match(result.stderr, /dotnet.*ENOENT/);
  assert.equal(readFileSync(other, 'utf8'), 'synthetic');
});

test('CI verifies fresh packages and runs isolated consumers and the BFF', () => {
  const workflow = readFileSync(join(repositoryRoot, '.github/workflows/ci.yml'), 'utf8');
  const job = workflow.split('  m6:')[1];
  assert.ok(job);
  let previous = -1;
  for (const command of [
    'node-version: 20',
    'MOAV_NODE20=$(command -v node)',
    'node-version: 24',
    'npm ci',
    'playwright install --with-deps chromium',
    'node scripts/pack-m6.mjs',
    'node scripts/check-package-metadata.mjs --self-test',
    'node scripts/m6-package-smoke.mjs --packages artifacts/m6/packages --suite isolation-negative',
    'node scripts/m6-package-smoke.mjs --packages artifacts/m6/packages --suite all',
    'node scripts/m6-bff-smoke.mjs',
  ]) {
    const index = job.indexOf(command);
    assert.ok(index > previous, command);
    previous = index;
  }
  assert.doesNotMatch(job, /continue-on-error: true/);
});
