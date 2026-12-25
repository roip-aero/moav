<script setup lang="ts">
import type { ExportRequest } from '@moav/client';
import { computed, ref } from 'vue';
import SectionCard from '../../components/SectionCard.vue';
import SelectField from '../../components/SelectField.vue';
import { formatBytes } from '../../format';
import { EXPORT_FORMATS } from './export';
import FailureState from './FailureState.vue';
import { useHistoryStore } from './store';

const store = useHistoryStore();
const format = ref<ExportRequest['format']>('zip');

const formats = computed(() =>
  (Object.keys(EXPORT_FORMATS) as ExportRequest['format'][]).map((value) => ({
    value,
    title: EXPORT_FORMATS[value].label,
    props: { disabled: value === 'csv' && !store.csvAvailable },
  })),
);
const unavailable = computed(() => format.value === 'csv' && !store.csvAvailable);
const running = computed(() => store.exporting.status === 'running');
</script>

<template>
  <SectionCard title="Export">
    <p class="mb-3 moav-muted moav-caption">
      Saves the raw observations of the query's streams, interval and filters, once the whole transfer is verified.
    </p>
    <SelectField v-model="format" label="Format" :items="formats" data-testid="history-export-format" />
    <p v-if="unavailable" class="mt-2 moav-caption" data-testid="history-export-csv-unavailable">
      CSV cannot hold array or object values. Choose ZIP.
    </p>
    <p v-else-if="store.inputProblem" class="mt-2 moav-muted moav-caption">{{ store.inputProblem }}</p>
    <div class="d-flex flex-wrap ga-2 mt-3">
      <v-btn
        :disabled="store.inputProblem !== null || unavailable || running"
        data-testid="history-export"
        @click="store.startExport(format)"
      >
        Export
      </v-btn>
      <v-btn v-if="running" variant="text" data-testid="history-export-cancel" @click="store.cancelExport()">
        Cancel
      </v-btn>
    </div>
    <!-- Outside the live region: it changes with every received block. -->
    <div v-if="running" class="mt-3 moav-caption">
      <v-progress-linear indeterminate color="primary" aria-label="Export in progress" />
      Received {{ formatBytes(store.exporting.bytes) }}
    </div>
    <div class="result moav-caption" role="status" data-testid="history-export-status">
      <template v-if="running">Exporting…</template>
      <template v-else-if="store.exporting.status === 'done'">
        Saved {{ store.exporting.fileName }} ({{ formatBytes(store.exporting.bytes) }})
      </template>
      <template v-else-if="store.exporting.status === 'cancelled'">Export cancelled. No file was saved.</template>
      <template v-else-if="store.exporting.status === 'failed'">Export failed. No file was saved.</template>
    </div>
    <FailureState
      v-if="store.exporting.failure"
      :failure="store.exporting.failure"
      class="mt-2"
      @retry="store.startExport(format)"
    />
  </SectionCard>
</template>

<style scoped>
.result {
  margin-top: var(--moav-space-sm);
  overflow-wrap: anywhere;
}

.result:empty {
  margin: 0;
}
</style>
