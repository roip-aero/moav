<script setup lang="ts">
import { computed, onMounted, watch } from 'vue';
import EmptyState from '../../components/EmptyState.vue';
import ErrorState from '../../components/ErrorState.vue';
import LiveAnnouncer from '../../components/LiveAnnouncer.vue';
import LoadingState from '../../components/LoadingState.vue';
import PageHeader from '../../components/PageHeader.vue';
import { formatTimestamp } from '../../format';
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

/** The loading and failure states announce themselves. */
const announcement = computed(() => {
  if (store.loading || !store.result) return '';
  return store.result.empty ? 'The query found no observations.' : 'The query result is shown.';
});
</script>

<template>
  <PageHeader
    title="History"
    description="Compare recorded streams over an interval, zoom in to single observations and open the report each came from."
  />
  <LiveAnnouncer :message="announcement" />
  <FailureState v-if="store.blocked" :failure="store.blocked" class="mb-4" @retry="store.check()" />
  <ErrorState
    v-if="!session.catalog && session.catalogError"
    :message="`Streams cannot be listed, the catalog is unavailable: ${session.catalogError}`"
    class="mb-4"
    data-testid="catalog-error"
    @retry="session.retryCatalog()"
  />
  <LoadingState v-else-if="!session.catalog" message="Loading the recorded streams…" data-testid="catalog-loading" />

  <div class="layout">
    <div class="column">
      <QueryForm />
      <ExportPanel class="export" />
    </div>
    <div class="column">
      <v-btn v-if="store.zoomedFrom" class="back" data-testid="history-zoom-back" @click="store.zoomBack()">
        Back to {{ formatTimestamp(store.zoomedFrom.from) }} to {{ formatTimestamp(store.zoomedFrom.to, true) }}
      </v-btn>
      <LoadingState v-if="store.loading" message="Reading recorded observations…" data-testid="history-loading" />
      <FailureState v-else-if="store.failure" :failure="store.failure" @retry="store.run()" />
      <template v-else-if="store.result">
        <CoverageSummary
          :metadata="store.result.page.metadata"
          :missing-source-count="store.result.page.missingSourceCount"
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
      <EmptyState
        v-else
        title="No query yet"
        message="Pick streams and an interval, then run the query. Live can hand over its selection and visible interval."
        data-testid="history-idle"
      />
      <ParentReport v-if="store.parent" />
    </div>
  </div>
</template>

<style scoped>
.layout {
  display: grid;
  gap: var(--moav-space-md);
  align-items: start;
}

.column {
  display: grid;
  gap: var(--moav-space-md);
  min-width: 0;
}

.back {
  justify-self: start;
}

@media (min-width: 1200px) {
  .layout {
    grid-template-columns: 22rem minmax(0, 1fr);
  }
}

/* On one column, the form leads to its result and the export comes last. */
@media (max-width: 1199px) {
  .column:first-child {
    display: contents;
  }

  .export {
    order: 1;
  }
}
</style>
