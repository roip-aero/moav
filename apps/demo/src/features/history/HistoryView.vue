<script setup lang="ts">
import { onMounted, watch } from 'vue';
import EmptyState from '../../components/EmptyState.vue';
import LoadingState from '../../components/LoadingState.vue';
import { useInvestigationStore } from '../../stores/investigation';
import { useSessionStore } from '../../stores/session';
import BucketChart from './BucketChart.vue';
import CoverageSummary from './CoverageSummary.vue';
import ExportPanel from './ExportPanel.vue';
import FailureState from './FailureState.vue';
import ParentReport from './ParentReport.vue';
import QueryForm from './QueryForm.vue';
import RawTable from './RawTable.vue';
import TransitionList from './TransitionList.vue';
import { useHistoryStore } from './store';

const session = useSessionStore();
const investigation = useInvestigationStore();
const store = useHistoryStore();

onMounted(() => {
  store.applyContext();
  void store.check();
});
watch(
  () => investigation.openRequests,
  () => store.applyContext(),
);
watch(
  () => session.epoch,
  () => void store.check(),
);
</script>

<template>
  <FailureState v-if="store.blocked" :failure="store.blocked" class="mb-4" @retry="store.check()" />
  <QueryForm class="mb-4" />
  <v-btn v-if="store.zoomedFrom" variant="text" class="mb-2" data-testid="history-zoom-back" @click="store.zoomBack()">
    Back to {{ store.zoomedFrom.from }} – {{ store.zoomedFrom.to }}
  </v-btn>

  <LoadingState v-if="store.loading" />
  <FailureState v-else-if="store.failure" :failure="store.failure" class="mb-4" @retry="store.run()" />
  <template v-else-if="store.result">
    <CoverageSummary
      :metadata="store.result.page.metadata"
      :missing-source-count="store.result.page.missingSourceCount"
      class="mb-4"
    />
    <EmptyState
      v-if="store.result.empty"
      title="No observations"
      message="Nothing matches. Widen the interval, relax the quality and flag filters, or pick other streams."
      data-testid="history-empty"
    />
    <RawTable v-else-if="store.result.mode === 'raw'" />
    <BucketChart v-else-if="store.result.mode === 'numericBuckets'" />
    <TransitionList v-else />
  </template>
  <EmptyState v-else message="Pick streams and an interval, then run the query." data-testid="history-idle" />

  <ParentReport v-if="store.parent" class="mt-4" />
  <ExportPanel class="mt-4" />
</template>
