<script setup lang="ts">
import type { ExportRequest } from '@moav/client';
import { computed, ref } from 'vue';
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
  <v-card>
    <v-card-title>Export</v-card-title>
    <v-card-text>
      <p class="mb-2">
        Raw observations of the streams, interval, time basis and filters above. The file is saved only after the whole
        transfer is verified.
      </p>
      <v-select v-model="format" label="Format" :items="formats" data-testid="history-export-format" />
      <p v-if="unavailable" data-testid="history-export-csv-unavailable">
        CSV cannot hold array or object values. Choose ZIP.
      </p>
      <p v-else-if="store.inputProblem" class="text-medium-emphasis">{{ store.inputProblem }}</p>
      <div role="status" data-testid="history-export-status">
        <template v-if="running">
          <v-progress-linear indeterminate aria-label="Export in progress" />
          Receiving: {{ store.exporting.bytes }} bytes
        </template>
        <template v-else-if="store.exporting.status === 'done'">
          Saved {{ store.exporting.fileName }} ({{ store.exporting.bytes }} bytes)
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
    </v-card-text>
    <v-card-actions>
      <v-btn
        variant="tonal"
        :disabled="store.inputProblem !== null || unavailable || running"
        data-testid="history-export"
        @click="store.startExport(format)"
      >
        Export
      </v-btn>
      <v-btn v-if="running" variant="text" data-testid="history-export-cancel" @click="store.cancelExport()">
        Cancel
      </v-btn>
    </v-card-actions>
  </v-card>
</template>
