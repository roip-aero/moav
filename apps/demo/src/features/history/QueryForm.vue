<script setup lang="ts">
import { BUCKET_COUNTS, FILTER_FLAGS, FLAG_LABELS } from './model';
import type { FilterFlag, FlagFilter } from './model';
import { useHistoryStore } from './store';

const store = useHistoryStore();

const MODES = [
  { title: 'Raw observations', value: 'raw' },
  { title: 'Numeric buckets', value: 'numericBuckets' },
  { title: 'State transitions', value: 'stateTransitions' },
];
const BASES = [
  { title: 'Receipt time', value: 'received' },
  { title: 'Source time', value: 'source' },
];
const POLICIES = [
  { title: 'All observations', value: 'allObservations' },
  { title: 'Exclude duplicates', value: 'excludeDuplicates' },
  { title: 'Valid measurements only', value: 'validMeasurements' },
];
const FILTERS = [
  { title: 'Show', value: 'any' },
  { title: 'Only', value: 'only' },
  { title: 'Hide', value: 'hide' },
];
const RECENT = [1, 5, 15, 60];

function setFlag(flag: FilterFlag, value: FlagFilter): void {
  store.form.flags = { ...store.form.flags, [flag]: value };
}
</script>

<template>
  <v-card>
    <v-card-title>Historical investigation</v-card-title>
    <v-card-text>
      <v-select
        v-model="store.form.selected"
        label="Streams"
        :items="store.options"
        multiple
        chips
        closable-chips
        no-data-text="No signals in the catalog"
        data-testid="history-streams"
      />
      <v-row dense>
        <v-col cols="12" sm="6">
          <v-text-field v-model="store.form.from" label="From (UTC, included)" data-testid="history-from" />
        </v-col>
        <v-col cols="12" sm="6">
          <v-text-field v-model="store.form.to" label="To (UTC, excluded)" data-testid="history-to" />
        </v-col>
      </v-row>
      <div class="d-flex flex-wrap ga-2 mb-4">
        <v-btn
          v-for="minutes in RECENT"
          :key="minutes"
          size="small"
          variant="tonal"
          :data-testid="`history-last-${minutes}`"
          @click="store.lastMinutes(minutes)"
        >
          Last {{ minutes }} min
        </v-btn>
      </div>
      <v-row dense>
        <v-col cols="12" sm="4">
          <v-select v-model="store.form.mode" label="Mode" :items="MODES" data-testid="history-mode" />
        </v-col>
        <v-col cols="12" sm="4">
          <v-select v-model="store.form.timeBasis" label="Time basis" :items="BASES" data-testid="history-basis" />
        </v-col>
        <v-col cols="12" sm="4">
          <v-select
            v-model="store.form.qualityPolicy"
            label="Quality policy"
            :items="POLICIES"
            data-testid="history-quality"
          />
        </v-col>
        <v-col v-for="flag in FILTER_FLAGS" :key="flag" cols="12" sm="4">
          <v-select
            :model-value="store.form.flags[flag]"
            :label="`${FLAG_LABELS[flag]} observations`"
            :items="FILTERS"
            :data-testid="`history-flag-${flag}`"
            @update:model-value="setFlag(flag, $event as FlagFilter)"
          />
        </v-col>
        <v-col v-if="store.form.mode === 'numericBuckets'" cols="12" sm="4">
          <v-select
            v-model="store.form.bucketCount"
            label="Buckets"
            :items="[...BUCKET_COUNTS]"
            data-testid="history-buckets-count"
          />
        </v-col>
      </v-row>
      <p v-if="store.queryProblem" class="text-medium-emphasis" role="status" data-testid="history-problem">
        {{ store.queryProblem }}
      </p>
    </v-card-text>
    <v-card-actions>
      <v-btn
        variant="flat"
        color="primary"
        :disabled="store.queryProblem !== null"
        :loading="store.loading"
        data-testid="history-run"
        @click="store.run()"
      >
        Run query
      </v-btn>
    </v-card-actions>
  </v-card>
</template>
