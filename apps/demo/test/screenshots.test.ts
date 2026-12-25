import { readFileSync, readdirSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

// The committed evidence of the workflows. `MOAV_SCREENSHOTS=1 npm run test:e2e` writes it again.
const folder = fileURLToPath(new URL('../../../docs/implementation/m8-screenshots', import.meta.url));
const files = readdirSync(folder);
const images = files.filter((f) => f.endsWith('.png'));
const size = (file: string): number => statSync(path.join(folder, file)).size;

describe('screenshot evidence', () => {
  it.each(['w1-', 'w2-', 'w3-', 'w4-', 'w5-', 'w6-', 'w7-', 'dark-', 'narrow-'])('has an image %s*', (prefix) => {
    expect(images.some((f) => f.startsWith(prefix))).toBe(true);
  });

  it('stays small', () => {
    expect(images.filter((f) => size(f) > 300 * 1024)).toEqual([]);
    expect(files.reduce((sum, f) => sum + size(f), 0)).toBeLessThanOrEqual(4 * 1024 * 1024);
  });

  it('holds PNG images only, each listed in the index', () => {
    const signature = Buffer.from([0x89, 0x50, 0x4e, 0x47]);
    expect(images.filter((f) => !readFileSync(path.join(folder, f)).subarray(0, 4).equals(signature))).toEqual([]);
    const index = readFileSync(path.join(folder, 'README.md'), 'utf8');
    const listed = [...index.matchAll(/\]\(([\w-]+\.png)\)/g)].map((m) => m[1]);
    expect([...new Set(listed)].sort()).toEqual([...images].sort());
    expect(files.filter((f) => !f.endsWith('.png'))).toEqual(['README.md']);
  });
});
