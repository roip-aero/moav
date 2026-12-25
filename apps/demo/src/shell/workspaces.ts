import { buildRegistry } from './registry';
import type { WorkspaceModule } from './registry';

/** Every workspace found under `src/features/`. */
export const workspaces = buildRegistry(import.meta.glob<WorkspaceModule>('../features/*/index.ts', { eager: true }));
