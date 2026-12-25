import type { Workspace } from '../../shell/registry';
import SourcesView from './SourcesView.vue';

const workspace: Workspace = {
  id: 'sources',
  title: 'Sources',
  order: 30,
  // A server stack.
  icon: 'M4 3h16v5H4V3m0 7h16v5H4v-5m0 7h16v4H4v-4m2-12v1h2V5H6m0 7v1h2v-1H6m0 6.5v1h2v-1H6Z',
  component: SourcesView,
};

export default workspace;
