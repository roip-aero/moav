import type { Component } from 'vue';

/**
 * A workspace of the application: the default export of `src/features/<id>/index.ts`. Adding such a folder is all it
 * takes to add a workspace to the navigation.
 */
export interface Workspace {
  /** Unique; also the address (`#/<id>`). */
  readonly id: string;
  readonly title: string;
  /** Position in the navigation, ascending. */
  readonly order: number;
  /** SVG path data on a 24 × 24 grid. */
  readonly icon: string;
  readonly component: Component;
}

export interface WorkspaceModule {
  readonly default: Workspace;
}

/** The workspaces of the given modules in navigation order. Throws on a duplicate id. */
export function buildRegistry(modules: Readonly<Record<string, WorkspaceModule>>): readonly Workspace[] {
  const paths = new Map<string, string>();
  const workspaces = Object.entries(modules).map(([path, module]) => {
    const workspace = module.default;
    const other = paths.get(workspace.id);
    if (other !== undefined) {
      throw new Error(`Duplicate workspace id '${workspace.id}' in ${other} and ${path}.`);
    }
    paths.set(workspace.id, path);
    return workspace;
  });
  return workspaces.sort((a, b) => a.order - b.order || a.id.localeCompare(b.id));
}
