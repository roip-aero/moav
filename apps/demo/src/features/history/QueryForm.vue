<script setup lang="ts">
import SectionCard from '../../components/SectionCard.vue';
import SelectField from '../../components/SelectField.vue';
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
  <SectionCard title="Query">
    <form class="form" novalidate @submit.prevent="store.run()">
      <SelectField
        v-model="store.form.selected"
        class="wide"
        label="Streams"
        :items="store.options"
        multiple
        chips
        closable-chips
        no-data-text="No signals in the catalog"
        data-testid="history-streams"
      />
      <v-text-field v-model="store.form.from" label="From (UTC, included)" data-testid="history-from" />
      <v-text-field v-model="store.form.to" label="To (UTC, excluded)" data-testid="history-to" />
      <div class="recent wide" role="group" aria-label="Recent intervals">
        <v-btn
          v-for="minutes in RECENT"
          :key="minutes"
          size="small"
          :aria-label="`Last ${minutes} min`"
          :data-testid="`history-last-${minutes}`"
          @click="store.lastMinutes(minutes)"
        >
          {{ minutes }} min
        </v-btn>
      </div>
      <SelectField v-model="store.form.mode" label="Mode" :items="MODES" data-testid="history-mode" />
      <SelectField
        v-if="store.form.mode === 'numericBuckets'"
        v-model="store.form.bucketCount"
        label="Buckets"
        :items="[...BUCKET_COUNTS]"
        data-testid="history-buckets-count"
      />
      <SelectField v-model="store.form.timeBasis" label="Time basis" :items="BASES" data-testid="history-basis" />
      <SelectField
        v-model="store.form.qualityPolicy"
        label="Quality policy"
        :items="POLICIES"
        data-testid="history-quality"
      />
      <SelectField
        v-for="flag in FILTER_FLAGS"
        :key="flag"
        :model-value="store.form.flags[flag]"
        :label="`${FLAG_LABELS[flag]} observations`"
        :items="FILTERS"
        :data-testid="`history-flag-${flag}`"
        @update:model-value="setFlag(flag, $event as FlagFilter)"
      />
      <p v-if="store.queryProblem" class="wide moav-muted moav-caption" role="status" data-testid="history-problem">
        {{ store.queryProblem }}
      </p>
      <v-btn
        class="wide"
        type="submit"
        variant="flat"
        color="primary"
        :disabled="store.queryProblem !== null"
        :loading="store.loading"
        data-testid="history-run"
      >
        Run query
      </v-btn>
    </form>
  </SectionCard>
</template>

<style scoped>
.form {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 17rem), 1fr));
  gap: 0.75rem;
  align-items: start;
  padding-top: var(--moav-space-xs);
}

.wide {
  grid-column: 1 / -1;
  margin: 0;
}

.recent {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  gap: var(--moav-space-sm);
}
</style>
