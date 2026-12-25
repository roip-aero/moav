import { describe, expect, it } from 'vitest';
import { buildRegistry } from '../../src/shell/registry';
import type { WorkspaceModule } from '../../src/shell/registry';
import { workspaces } from '../../src/shell/workspaces';

function module(id: string, order: number): WorkspaceModule {
  return { default: { id, order, title: id.toUpperCase(), icon: 'M0 0', component: {} } };
}

describe('workspace registry', () => {
  it('orders workspaces by order, then id', () => {
    const registry = buildRegistry({
      '../features/c/index.ts': module('c', 30),
      '../features/z/index.ts': module('z', 10),
      '../features/b/index.ts': module('b', 20),
      '../features/a/index.ts': module('a', 20),
    });
    expect(registry.map((w) => w.id)).toEqual(['z', 'a', 'b', 'c']);
  });

  it('rejects duplicate ids and names both folders', () => {
    expect(() =>
      buildRegistry({ '../features/one/index.ts': module('same', 1), '../features/two/index.ts': module('same', 2) }),
    ).toThrow(/same.*features\/one.*features\/two/);
  });

  it('loads every feature folder of the application', () => {
    expect(workspaces.map((w) => w.id)).toContain('live');
  });
});
