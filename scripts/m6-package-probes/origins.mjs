// Proves that every Moav dependency an isolated consumer resolved is one of the freshly packed artifacts.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { lstatSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { readTarball } from '../check-package-metadata.mjs';

const samePath = (a, b) => {
  const normal = (path) => (process.platform === 'win32' ? resolve(path).toLowerCase() : resolve(path));
  return normal(a) === normal(b);
};
const json = (path) => JSON.parse(readFileSync(path, 'utf8'));

export function verifyNuGet({ projectDir, cacheDir, feedDir, version, required }) {
  const { libraries } = json(join(projectDir, 'obj', 'project.assets.json'));
  const found = [];
  for (const [key, library] of Object.entries(libraries)) {
    const [id, resolved] = key.split('/');
    if (!id.startsWith('Moav.')) continue;
    assert.equal(library.type, 'package', `${id} is not a package`);
    assert.equal(resolved, version, `${id} resolved to another version`);
    const lower = id.toLowerCase();
    const installed = join(cacheDir, lower, version.toLowerCase());
    const { source } = json(join(installed, '.nupkg.metadata'));
    assert.ok(samePath(source, feedDir), `${id} came from ${source}`);
    const packed = readFileSync(join(feedDir, `${id}.${version}.nupkg`));
    const cached = readFileSync(join(installed, `${lower}.${version.toLowerCase()}.nupkg`));
    assert.ok(packed.equals(cached), `${id} differs from the packed artifact`);
    found.push(id);
  }
  for (const id of required) assert.ok(found.includes(id), `${id} was not resolved`);
  return found.sort();
}

export function verifyNpm({ consumerDir, tarball, version }) {
  const { packages } = json(join(consumerDir, 'package-lock.json'));
  const moav = Object.keys(packages).filter((key) => key.includes('node_modules/@moav/'));
  assert.deepEqual(moav, ['node_modules/@moav/client'], 'unexpected Moav packages');
  const entry = packages[moav[0]];
  assert.ok(!entry.link, '@moav/client is a link');
  assert.equal(entry.version, version, '@moav/client version');
  assert.ok(entry.resolved?.startsWith('file:'), `@moav/client came from ${entry.resolved}`);
  assert.ok(samePath(resolve(consumerDir, entry.resolved.slice('file:'.length)), tarball), 'another tarball');
  const content = readFileSync(tarball);
  assert.equal(entry.integrity, `sha512-${createHash('sha512').update(content).digest('base64')}`, 'integrity');
  const installed = join(consumerDir, 'node_modules', '@moav', 'client');
  assert.ok(!lstatSync(installed).isSymbolicLink(), '@moav/client is a symbolic link');
  for (const [name, packed] of readTarball(content)) {
    // npm may rewrite the manifest; every other file must be installed exactly as packed.
    if (name === 'package.json') continue;
    assert.ok(readFileSync(join(installed, name)).equals(packed), `installed ${name} differs from the tarball`);
  }
}
