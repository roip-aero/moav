import type { Workspace } from '../../shell/registry';
import HistoryView from './HistoryView.vue';

const workspace: Workspace = {
  id: 'history',
  title: 'History',
  order: 20,
  // A clock turning back.
  icon: 'M13 3a9 9 0 0 0-9 9H1l4 4 4-4H6a7 7 0 1 1 2 4.9l-1.4 1.4A9 9 0 1 0 13 3m-1 5v5l4.3 2.5.7-1.2-3.5-2.1V8H12Z',
  component: HistoryView,
};

export default workspace;
