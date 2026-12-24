import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, test } from 'node:test';
import { artifactNames, readFeed } from './feed.mjs';

const directories = [];
after(() => directories.forEach((path) => rmSync(path, { recursive: true, force: true })));

// Invented file contents: these cases fail on names, before any archive is opened or after it cannot be read.
function feed(names) {
  const directory = mkdtempSync(join(tmpdir(), 'moav-feed-test-'));
  directories.push(directory);
  for (const name of names) writeFileSync(join(directory, name), 'invented');
  return directory;
}

test('a feed has four NuGet packages and one tarball of one version', () => {
  assert.equal(artifactNames('1.2.3').length, 5);
  assert.ok(artifactNames('1.2.3').includes('moav-client-1.2.3.tgz'));
});

test('a directory without artifacts is rejected', () => {
  assert.throws(() => readFeed(feed([])), /no Moav artifacts/);
  assert.throws(() => readFeed(join(tmpdir(), 'moav-feed-does-not-exist')), /does not exist/);
});

test('every missing artifact is named', () => {
  for (const missing of artifactNames('1.2.3')) {
    const directory = feed(artifactNames('1.2.3').filter((name) => name !== missing));
    assert.throws(
      () => readFeed(directory),
      (error) => error.message.includes(`missing artifact ${missing}`),
    );
  }
});

test('mixed versions are rejected', () => {
  const directory = feed([...artifactNames('1.2.3'), 'Moav.Client.1.2.4.nupkg']);
  assert.throws(() => readFeed(directory), /more than one version/);
});

test('unreadable artifacts are rejected', () => {
  assert.throws(() => readFeed(feed(artifactNames('1.2.3'))), /cannot be read/);
});
