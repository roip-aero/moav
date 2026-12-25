<script setup lang="ts">
import TimeStamp from '../../components/TimeStamp.vue';
import { shownStatus } from './model';
import StatusChip from './StatusChip.vue';
import { MAX_TRACKED_REQUESTS, useOperationsStore } from './store';

const store = useOperationsStore();
</script>

<template>
  <div class="list">
    <v-alert v-if="store.dropped" type="info" class="mb-3" data-testid="requests-truncated">
      Only {{ MAX_TRACKED_REQUESTS }} requests are kept here; {{ store.dropped }} older ones were left out.
    </v-alert>
    <ul class="moav-choices" aria-label="Requests">
      <li v-for="request in store.requests" :key="request.requestId">
        <button
          type="button"
          :aria-current="request.requestId === store.selectedRequestId ? 'true' : undefined"
          data-testid="request-row"
          :data-request="request.requestId"
          @click="store.selectRequest(request.requestId)"
        >
          <span class="name">{{ request.operationId }}</span>
          <span class="state">
            <StatusChip :status="shownStatus(request.status, request.detail?.outcome?.error?.code)" />
            <TimeStamp class="moav-muted moav-caption" :value="request.acceptedAt" time-only />
          </span>
          <span v-if="request.missing" class="moav-caption">no longer known to the gateway</span>
        </button>
      </li>
    </ul>
  </div>
</template>

<style scoped>
.list {
  max-height: 32rem;
  overflow: auto;
  /* Room for the focus ring of the rows. */
  margin: 0 calc(-1 * var(--moav-space-sm));
  padding: var(--moav-space-xs) var(--moav-space-sm);
}

.state {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: var(--moav-space-xs) var(--moav-space-sm);
}
</style>
