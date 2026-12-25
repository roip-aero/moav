<script setup lang="ts">
import { computed } from 'vue';
import EmptyState from '../../components/EmptyState.vue';
import ErrorState from '../../components/ErrorState.vue';
import LiveAnnouncer from '../../components/LiveAnnouncer.vue';
import LoadingState from '../../components/LoadingState.vue';
import PageHeader from '../../components/PageHeader.vue';
import SectionCard from '../../components/SectionCard.vue';
import { useSessionStore } from '../../stores/session';
import { STATUS_LOOKS, shownStatus } from './model';
import OperationList from './OperationList.vue';
import RequestList from './RequestList.vue';
import RequestView from './RequestView.vue';
import SubmitForm from './SubmitForm.vue';
import { useOperationsStore } from './store';

// Tracking belongs to the store, not to this view: it goes on while other workspaces are open.
const store = useOperationsStore();
const session = useSessionStore();

/** Follows the status of the selected request, not its progress. */
const announcement = computed(() => {
  const request = store.selectedRequest;
  if (!request) return '';
  const status = shownStatus(request.status, request.detail?.outcome?.error?.code);
  return `Request ${request.operationId}: ${STATUS_LOOKS[status].label}.`;
});
</script>

<template>
  <PageHeader
    title="Operations"
    description="Send a request to a source, follow it from durable acceptance to its result, and cancel it on the way."
  />
  <LiveAnnouncer :message="announcement" />
  <ErrorState
    v-if="!session.catalog && session.catalogError"
    :message="`Catalog unavailable: ${session.catalogError}`"
    class="mb-4"
    data-testid="catalog-error"
    @retry="session.retryCatalog()"
  />
  <ErrorState
    v-else-if="store.operationsError"
    :message="`Operations unavailable: ${store.operationsError}`"
    class="mb-4"
    data-testid="operations-error"
    @retry="store.loadOperations()"
  />
  <v-alert v-if="store.trackingError" type="warning" class="mb-4" data-testid="tracking-error">
    Live updates were interrupted and are being restored: {{ store.trackingError }}
  </v-alert>

  <div class="layout">
    <SectionCard title="Available operations">
      <LoadingState
        v-if="!store.operationsLoaded && !store.operationsError && !session.catalogError"
        message="Loading operations…"
        data-testid="operations-loading"
      />
      <EmptyState
        v-else-if="store.operationsLoaded && !store.operations.length"
        title="No operations"
        message="No source declares an operation. Configure a provider that does, then read the list again."
        data-testid="operations-empty"
      >
        <v-btn size="small" @click="store.loadOperations()">Read again</v-btn>
      </EmptyState>
      <OperationList v-else-if="store.operationsLoaded" />
      <p v-else class="moav-muted mb-0">Nothing could be listed.</p>
    </SectionCard>

    <div class="column">
      <SubmitForm v-if="store.selected" :key="store.selectedKey ?? ''" />
      <SectionCard v-else title="New request">
        <EmptyState
          title="No operation picked"
          message="Pick an operation of a source to prepare its input and submit it."
          data-testid="no-operation"
        />
      </SectionCard>
      <SectionCard title="Requests">
        <EmptyState
          v-if="!store.requests.length"
          title="No requests yet"
          message="Requests submitted from this tab appear here, with their status, result and event log."
          data-testid="no-requests"
        />
        <div v-else class="requests">
          <RequestList />
          <RequestView v-if="store.selectedRequest" />
          <EmptyState v-else message="Pick a request to see its result and event log." />
        </div>
      </SectionCard>
    </div>
  </div>
</template>

<style scoped>
.layout,
.column {
  display: grid;
  gap: var(--moav-space-md);
  align-items: start;
  min-width: 0;
}

.requests {
  display: grid;
  gap: var(--moav-space-md) var(--moav-space-lg);
  align-items: start;
}

@media (min-width: 1200px) {
  .layout {
    grid-template-columns: 22rem minmax(0, 1fr);
  }
}

@media (min-width: 768px) {
  .requests {
    grid-template-columns: 15rem minmax(0, 1fr);
  }
}
</style>
