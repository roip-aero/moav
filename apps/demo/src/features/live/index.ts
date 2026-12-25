import type { Workspace } from '../../shell/registry';
import LiveView from './LiveView.vue';

const workspace: Workspace = {
  id: 'live',
  title: 'Live',
  order: 10,
  // A line chart.
  icon: 'M3 3h2v16h16v2H3V3m4 10 4-4 3 3 5-6 1.5 1.3-6.4 7.6-3.1-3.1-2.6 2.6L7 13Z',
  component: LiveView,
};

export default workspace;
