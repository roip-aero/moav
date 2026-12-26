<script setup lang="ts">
import { computed } from 'vue';
import DataView from '../../components/DataView.vue';
import ScrollArea from '../../components/ScrollArea.vue';
import TimeStamp from '../../components/TimeStamp.vue';
import { useSessionStore } from '../../stores/session';
import { STATUS_LOOKS, isTerminal, shownStatus } from './model';
import StatusChip from './StatusChip.vue';
import { MAX_EVENTS, useOperationsStore } from './store';

const session = useSessionStore();
const store = useOperationsStore();

const request = computed(() => store.selectedRequest);
const detail = computed(() => request.value?.detail);
const outcome = computed(() => detail.value?.outcome);
const source = computed(
  () =>
    session.catalog?.sources.find((s) => s.providerId === request.value?.providerId)?.displayName ||
    request.value?.providerId,
);
</script>

<template>
  <section v-if="request" data-testid="request-detail" :data-request="request.requestId" aria-label="Request detail">
    <div class="d-flex flex-wrap align-center ga-2 mb-3">
      <h3 class="moav-subheading mb-0">{{ request.operationId }}</h3>
      <StatusChip :status="shownStatus(request.status, outcome?.error?.code)" />
      <v-btn
        v-if="store.canCancel(request)"
        class="ml-auto"
        size="small"
        :disabled="request.status === 'cancellationRequested'"
        data-testid="cancel"
        @click="store.cancel(request.requestId)"
      >
        Cancel request
      </v-btn>
    </div>
    <v-alert v-if="store.cancelErrors[request.requestId]" type="error" class="mb-3">
      Cancellation failed: {{ store.cancelErrors[request.requestId] }}
    </v-alert>

    <div v-if="detail?.progress && !isTerminal(request.status)" class="mb-3" data-testid="progress">
      <v-progress-linear
        v-if="detail.progress.percent !== undefined"
        :model-value="detail.progress.percent"
        color="primary"
        aria-label="Request progress"
        height="10"
        rounded
      />
      <span class="moav-caption">
        {{ detail.progress.percent === undefined ? '' : `${detail.progress.percent}%` }}
        {{ detail.progress.stage }} {{ detail.progress.message }}
      </span>
    </div>

    <template v-if="outcome">
      <v-alert v-if="outcome.error" type="error" class="mb-3" data-testid="request-error">
        <code>{{ outcome.error.code }}</code>: {{ outcome.error.message }}
      </v-alert>
      <p v-if="outcome.effectUncertain" class="mb-3" data-testid="effect-uncertain">
        The underlying effect is uncertain: the work may or may not have happened.
      </p>
    </template>

    <div class="columns">
      <div v-if="request.status === 'succeeded' && outcome">
        <h4 class="moav-subheading">Result</h4>
        <DataView :value="outcome.result" label="Result" testid="result" />
      </div>
      <div v-if="detail">
        <h4 class="moav-subheading">Input</h4>
        <DataView :value="detail.input" label="Input" />
      </div>
      <div>
        <h4 class="moav-subheading">Request</h4>
        <dl class="moav-facts">
          <dt>Source</dt>
          <dd>{{ source }}</dd>
          <template v-if="detail?.entityId">
            <dt>Target</dt>
            <dd>{{ detail.entityId }}</dd>
          </template>
          <template v-if="detail">
            <dt>Accepted</dt>
            <dd><TimeStamp :value="detail.acceptedAt" /></dd>
            <dt>Deadline</dt>
            <dd><TimeStamp :value="detail.deadline" /></dd>
          </template>
          <dt>Revision</dt>
          <dd>{{ request.revision }}</dd>
          <dt>Id</dt>
          <dd>
            <code data-testid="detail-id">{{ request.requestId }}</code>
          </dd>
        </dl>
      </div>
    </div>

    <h4 class="moav-subheading mt-4">Event log</h4>
    <p v-if="store.eventsError" role="alert">Events unavailable: {{ store.eventsError }}</p>
    <p v-if="store.eventsTruncated" class="moav-caption">Only the latest {{ MAX_EVENTS }} events are shown.</p>
    <ScrollArea label="Event log" max-height="14rem">
      <ol class="events moav-caption" data-testid="events">
        <li v-for="event in store.events" :key="event.revision" data-testid="event" :data-status="event.status">
          <span class="moav-muted">{{ event.revision }}</span>
          <TimeStamp :value="event.timestamp" time-only />
          <span>
            {{ STATUS_LOOKS[shownStatus(event.status, event.error?.code)].label }}
            <template v-if="event.progress?.percent !== undefined">{{ event.progress.percent }}%</template>
            <code v-if="event.error">{{ event.error.code }}</code>
          </span>
        </li>
      </ol>
    </ScrollArea>
  </section>
</template>

<style scoped>
section {
  min-width: 0;
}

.columns {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 16rem), 1fr));
  gap: var(--moav-space-md) var(--moav-space-lg);
  align-items: start;
}

.events {
  margin: 0;
  padding: 0;
  list-style: none;
}

.events li + li {
  border-top: 1px solid rgba(var(--v-border-color), var(--v-border-opacity));
}

.events li {
  display: grid;
  grid-template-columns: 1.5rem max-content minmax(0, 1fr);
  gap: var(--moav-space-sm);
  padding: 2px 0;
  overflow-wrap: anywhere;
}
</style>
