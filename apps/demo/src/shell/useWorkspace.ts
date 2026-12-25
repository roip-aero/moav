import { computed, onScopeDispose, ref, watch } from 'vue';
import { useInvestigationStore } from '../stores/investigation';
import type { Workspace } from './registry';

/**
 * The workspace on screen, addressed by the URL fragment `#/<id>` so it survives a reload. Follows the investigation
 * context when another workspace asks to open one. An unknown address shows the first workspace.
 */
export function useWorkspace(workspaces: readonly Workspace[]) {
  const investigation = useInvestigationStore();
  const address = ref(window.location.hash);
  const onHashChange = (): void => {
    address.value = window.location.hash;
  };
  window.addEventListener('hashchange', onHashChange);
  onScopeDispose(() => window.removeEventListener('hashchange', onHashChange));
  watch(
    () => investigation.openRequests,
    () => {
      if (workspaces.some((w) => w.id === investigation.targetWorkspaceId)) {
        window.location.hash = `#/${investigation.targetWorkspaceId}`;
      }
    },
  );
  return computed(() => workspaces.find((w) => `#/${w.id}` === address.value) ?? workspaces[0]);
}
