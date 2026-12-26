<script setup lang="ts">
import type { HistoryAvailability } from '@moav/client';
import { computed } from 'vue';
import TimeStamp from '../../components/TimeStamp.vue';
import ToneChip from '../../components/ToneChip.vue';
import { formatDuration } from '../../format';
import { coverageWarnings } from './model';

const props = defineProps<{ metadata: HistoryAvailability; missingSourceCount: number }>();
const warnings = computed(() => coverageWarnings(props.metadata, props.missingSourceCount));
const status = computed(() => props.metadata.receiptCoverage.status);
</script>

<template>
  <section aria-label="Coverage and availability">
    <dl class="coverage" data-testid="history-coverage">
      <div>
        <dt>Coverage by receipt time</dt>
        <dd>
          <ToneChip :tone="status === 'complete' ? 'success' : 'warning'">{{ status }}</ToneChip>
        </dd>
      </div>
      <div>
        <dt>Retained</dt>
        <dd>
          <template v-if="metadata.available">
            <TimeStamp :value="metadata.available.from" /> to <TimeStamp :value="metadata.available.to" />
          </template>
          <template v-else>nothing yet</template>
        </dd>
      </div>
      <div>
        <dt>Recorder lag</dt>
        <dd>{{ formatDuration(Number(metadata.recordingLagMs)) }}</dd>
      </div>
    </dl>
    <v-alert
      v-for="warning in warnings"
      :key="warning.id"
      type="warning"
      :title="warning.title"
      :text="warning.text"
      class="mt-3"
      :data-testid="`history-warning-${warning.id}`"
    />
  </section>
</template>

<style scoped>
.coverage {
  display: flex;
  flex-wrap: wrap;
  gap: var(--moav-space-sm) var(--moav-space-xl);
  margin: 0;
  padding: 0.75rem var(--moav-space-md);
  border: 1px solid rgba(var(--v-border-color), var(--v-border-opacity));
  border-radius: var(--moav-radius-card);
  background: rgb(var(--v-theme-surface));
  font-size: var(--moav-text-caption);
}

dt {
  color: rgba(var(--v-theme-on-surface), var(--v-medium-emphasis-opacity));
}

dd {
  margin: 0;
}
</style>
