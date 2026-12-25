<script setup lang="ts">
import { computed } from 'vue';
import LoadingState from '../../components/LoadingState.vue';
import { payloadText } from './payload';
import type { Selected } from './selection';
import { useMoavStore } from './store';

const store = useMoavStore();

const reports = computed(() =>
  store.selections
    .filter((s): s is Selected & { kind: 'report' } => s.kind === 'report')
    .map((selected) => ({
      ...store.describe(selected),
      id: selected.id,
      key: selected.key,
      row: store.data.reports.get(selected.id),
    })),
);
</script>

<template>
  <section
    v-for="report in reports"
    :key="report.id"
    class="mb-4"
    data-testid="report-card"
    :data-provider="report.key.providerId"
    :data-report="report.key.reportId"
  >
    <h3 class="text-subtitle-1 d-flex align-center flex-wrap ga-2">
      {{ [report.source, report.entity, report.name].filter(Boolean).join(' · ') }}
      <v-chip size="small" data-testid="report-status">{{ report.row?.status ?? 'subscribing' }}</v-chip>
      <v-btn size="x-small" variant="text" class="ml-auto" data-testid="remove-report" @click="store.remove(report.id)">
        Remove
      </v-btn>
    </h3>
    <v-alert v-if="report.row?.notice" type="warning" variant="tonal" class="mb-2">{{ report.row.notice }}</v-alert>
    <v-alert v-if="report.row?.error" type="error" variant="tonal" class="mb-2">
      {{ report.row.error }}
      <template #append>
        <v-btn variant="text" @click="store.retry(report.id)">Resubscribe</v-btn>
      </template>
    </v-alert>
    <template v-if="report.row?.latest">
      <p class="text-body-2">
        Received <code data-testid="report-received">{{ report.row.latest.receivedTimestamp }}</code>, source time
        {{ report.row.latest.sourceTimestamp ?? '(not provided)' }}, {{ report.row.latest.validity }},
        {{ report.row.delivery }} ({{ report.row.origin }})
      </p>
      <pre data-testid="report-payload">{{ payloadText(report.row.latest.data) }}</pre>
    </template>
    <LoadingState v-else message="Waiting for a report…" />
  </section>
</template>

<style scoped>
pre {
  max-height: 16rem;
  overflow: auto;
  font-size: var(--moav-text-caption);
}
</style>
