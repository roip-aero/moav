import type { Workspace } from '../../shell/registry';
import OperationsView from './OperationsView.vue';

const workspace: Workspace = {
  id: 'operations',
  title: 'Operations',
  order: 30,
  // A play triangle in a circle.
  icon: 'M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20m0 18a8 8 0 1 1 0-16 8 8 0 0 1 0 16M10 7.5v9l7-4.5-7-4.5Z',
  component: OperationsView,
};

export default workspace;
