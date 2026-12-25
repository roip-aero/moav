<script setup lang="ts">
import type { HistoryAvailability } from '@moav/client';
import { computed } from 'vue';
import { coverageWarnings } from './model';

const props = defineProps<{ metadata: HistoryAvailability; missingSourceCount: number }>();
const warnings = computed(() => coverageWarnings(props.metadata, props.missingSourceCount));
</script>

<template>
  <section aria-label="Coverage and availability">
    <p data-testid="history-coverage">
      Coverage (receipt time): <strong>{{ metadata.receiptCoverage.status }}</strong>
      · Retained:
      <template v-if="metadata.available">{{ metadata.available.from }} – {{ metadata.available.to }}</template>
      <template v-else>nothing yet</template>
      · Recorder lag: {{ String(metadata.recordingLagMs) }} ms
    </p>
    <v-alert
      v-for="warning in warnings"
      :key="warning.id"
      type="warning"
      variant="tonal"
      density="compact"
      :title="warning.title"
      :text="warning.text"
      class="mb-2"
      :data-testid="`history-warning-${warning.id}`"
    />
  </section>
</template>
