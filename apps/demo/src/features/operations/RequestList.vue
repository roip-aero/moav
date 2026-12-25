<script setup lang="ts">
import EmptyState from '../../components/EmptyState.vue';
import { shownStatus } from './model';
import StatusChip from './StatusChip.vue';
import { MAX_TRACKED_REQUESTS, useOperationsStore } from './store';

const store = useOperationsStore();
</script>

<template>
  <v-alert v-if="store.dropped" type="info" variant="tonal" class="mb-3" data-testid="requests-truncated">
    Only {{ MAX_TRACKED_REQUESTS }} requests are kept here; {{ store.dropped }} older ones were left out.
  </v-alert>
  <EmptyState v-if="!store.requests.length" message="Requests submitted from this tab appear here." />
  <v-list v-else density="compact" aria-label="Requests">
    <v-list-item
      v-for="request in store.requests"
      :key="request.requestId"
      :active="request.requestId === store.selectedRequestId"
      :aria-current="request.requestId === store.selectedRequestId ? 'true' : undefined"
      data-testid="request-row"
      :data-request="request.requestId"
      @click="store.selectRequest(request.requestId)"
    >
      <v-list-item-title class="text-wrap">
        {{ request.operationId }} <span class="text-medium-emphasis">v{{ request.operationVersion }}</span>
      </v-list-item-title>
      <div class="d-flex flex-wrap align-center ga-2">
        <StatusChip :status="shownStatus(request.status, request.detail?.outcome?.error?.code)" />
        <span v-if="request.detail?.progress?.percent !== undefined" class="text-body-2">
          {{ request.detail.progress.percent }}%
        </span>
        <span v-if="request.missing" class="text-body-2">no longer known to the gateway</span>
        <code class="text-caption moav-id">{{ request.requestId }}</code>
      </div>
    </v-list-item>
  </v-list>
</template>

<style scoped>
.moav-id {
  overflow-wrap: anywhere;
}
</style>
