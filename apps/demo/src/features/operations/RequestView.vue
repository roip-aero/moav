<script setup lang="ts">
import { computed } from 'vue';
import { shownStatus } from './model';
import { jsonText } from './schema';
import StatusChip from './StatusChip.vue';
import { MAX_EVENTS, useOperationsStore } from './store';

const store = useOperationsStore();

const request = computed(() => store.selectedRequest);
const detail = computed(() => request.value?.detail);
const outcome = computed(() => detail.value?.outcome);
</script>

<template>
  <section v-if="request" data-testid="request-detail" :data-request="request.requestId" aria-label="Request detail">
    <div class="d-flex flex-wrap align-center ga-2 mb-2">
      <h3 class="text-subtitle-1">{{ request.operationId }} v{{ request.operationVersion }}</h3>
      <StatusChip :status="shownStatus(request.status, outcome?.error?.code)" />
      <v-btn
        v-if="store.canCancel(request)"
        class="ml-auto"
        size="small"
        variant="outlined"
        :disabled="request.status === 'cancellationRequested'"
        data-testid="cancel"
        @click="store.cancel(request.requestId)"
      >
        Cancel request
      </v-btn>
    </div>
    <p class="text-caption moav-wrap">
      <code data-testid="detail-id">{{ request.requestId }}</code> · {{ request.providerId }} · revision
      {{ request.revision }}
      <template v-if="detail?.entityId"> · entity {{ detail.entityId }}</template>
      <template v-if="detail"> · accepted {{ detail.acceptedAt }} · deadline {{ detail.deadline }}</template>
    </p>
    <v-alert v-if="store.cancelErrors[request.requestId]" type="error" variant="tonal" class="mb-2">
      Cancellation failed: {{ store.cancelErrors[request.requestId] }}
    </v-alert>

    <div v-if="detail?.progress" class="mb-2" data-testid="progress">
      <v-progress-linear
        v-if="detail.progress.percent !== undefined"
        :model-value="detail.progress.percent"
        aria-label="Request progress"
        height="8"
      />
      <span class="text-body-2">
        {{ detail.progress.percent === undefined ? '' : `${detail.progress.percent}%` }}
        {{ detail.progress.stage }} {{ detail.progress.message }}
      </span>
    </div>

    <template v-if="outcome">
      <v-alert v-if="outcome.error" type="error" variant="tonal" class="mb-2" data-testid="request-error">
        <code>{{ outcome.error.code }}</code>: {{ outcome.error.message }}
      </v-alert>
      <p v-if="outcome.effectUncertain" class="text-body-2" data-testid="effect-uncertain">
        The underlying effect is uncertain: the work may or may not have happened.
      </p>
      <template v-if="request.status === 'succeeded'">
        <h4 class="text-subtitle-2">Result</h4>
        <pre class="moav-code" data-testid="result">{{ jsonText(outcome.result) }}</pre>
      </template>
    </template>
    <template v-if="detail">
      <h4 class="text-subtitle-2">Input</h4>
      <pre class="moav-code">{{ jsonText(detail.input) }}</pre>
    </template>

    <h4 class="text-subtitle-2">Event log</h4>
    <p v-if="store.eventsError" class="text-body-2" role="alert">Events unavailable: {{ store.eventsError }}</p>
    <p v-if="store.eventsTruncated" class="text-body-2">Only the latest {{ MAX_EVENTS }} events are shown.</p>
    <ol class="moav-events text-body-2" data-testid="events">
      <li v-for="event in store.events" :key="event.revision" data-testid="event" :data-status="event.status">
        {{ event.revision }}. {{ event.timestamp }} · {{ event.status }}
        <template v-if="event.progress?.percent !== undefined"> · {{ event.progress.percent }}%</template>
        <template v-if="event.error"> · {{ event.error.code }}</template>
      </li>
    </ol>
  </section>
</template>

<style scoped>
.moav-wrap {
  overflow-wrap: anywhere;
}
.moav-code {
  max-height: 16rem;
  overflow: auto;
  margin-bottom: var(--moav-space-sm);
  font-size: var(--moav-text-caption);
}
.moav-events {
  list-style: none;
  max-height: 16rem;
  overflow: auto;
}
</style>
