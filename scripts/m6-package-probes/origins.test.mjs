// Run with: node --test scripts/m6-package-probes/
import assert from 'node:assert/strict';
import { Buffer } from 'node:buffer';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { verifyNuGet } from './origins.mjs';

const version = '0.0.0-test';

function layout({ type = 'package', resolved = version, source, cached = 'packed' } = {}) {
  const root = mkdtempSync(join(tmpdir(), 'moav-origins-'));
  const feedDir = join(root, 'feed');
  const projectDir = join(root, 'project');
  const cacheDir = join(root, 'cache');
  const installed = join(cacheDir, 'moav.client', version);
  for (const dir of [feedDir, join(projectDir, 'obj'), installed]) mkdirSync(dir, { recursive: true });
  writeFileSync(join(feedDir, `Moav.Client.${version}.nupkg`), Buffer.from('packed'));
  writeFileSync(join(installed, `moav.client.${version}.nupkg`), Buffer.from(cached));
  writeFileSync(join(installed, '.nupkg.metadata'), JSON.stringify({ source: source ?? feedDir }));
  writeFileSync(
    join(projectDir, 'obj', 'project.assets.json'),
    JSON.stringify({ libraries: { [`Moav.Client/${resolved}`]: { type } } }),
  );
  return { root, options: { projectDir, cacheDir, feedDir, version, required: ['Moav.Client'] } };
}

for (const [name, change, problem] of [
  ['a project reference', { type: 'project' }, /not a package/],
  ['another version', { resolved: '0.1.0' }, /version/],
  ['a registry source', { source: 'https://api.nuget.org/v3/index.json' }, /came from/],
  ['other package content', { cached: 'stale' }, /differs/],
]) {
  test(`rejects ${name}`, () => {
    const { root, options } = layout(change);
    try {
      assert.throws(() => verifyNuGet(options), problem);
    } finally {
      rmSync(root, { recursive: true, force: true });
    }
  });
}

test('accepts the packed artifact and requires every expected package', () => {
  const { root, options } = layout();
  try {
    assert.deepEqual(verifyNuGet(options), ['Moav.Client']);
    assert.throws(() => verifyNuGet({ ...options, required: ['Moav.Contracts'] }), /Moav\.Contracts/);
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});
