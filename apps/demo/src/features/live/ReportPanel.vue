<script setup lang="ts">
import { computed } from 'vue';
import DataView from '../../components/DataView.vue';
import LoadingState from '../../components/LoadingState.vue';
import SectionCard from '../../components/SectionCard.vue';
import TimeStamp from '../../components/TimeStamp.vue';
import ToneChip from '../../components/ToneChip.vue';
import { inWords } from '../../format';
import type { Selected } from './selection';
import { STATUS_LOOKS } from './status';
import { useMoavStore } from './store';

const store = useMoavStore();

const reports = computed(() =>
  store.selections
    .filter((s): s is Selected & { kind: 'report' } => s.kind === 'report')
    .map((selected) => {
      const row = store.data.reports.get(selected.id);
      return {
        ...store.describe(selected),
        id: selected.id,
        key: selected.key,
        row,
        look: STATUS_LOOKS[row?.status ?? 'subscribing'],
      };
    }),
);
</script>

<template>
  <SectionCard
    v-for="report in reports"
    :key="report.id"
    :title="`${report.name} report`"
    :note="[report.source, report.entity].filter(Boolean).join(', ')"
    data-testid="report-card"
    :data-provider="report.key.providerId"
    :data-report="report.key.reportId"
  >
    <template #status>
      <ToneChip :tone="report.look.tone" data-testid="report-status">{{ report.look.label }}</ToneChip>
    </template>
    <template #actions>
      <v-btn
        size="x-small"
        :aria-label="`Remove report ${report.source} ${report.name}`"
        data-testid="remove-report"
        @click="store.remove(report.id)"
      >
        Remove
      </v-btn>
    </template>
    <v-alert v-if="report.row?.notice" type="warning" class="mb-2">{{ report.row.notice }}</v-alert>
    <v-alert v-if="report.row?.error" type="error" class="mb-2">
      {{ report.row.error }}
      <template #append>
        <v-btn size="small" @click="store.retry(report.id)">Resubscribe</v-btn>
      </template>
    </v-alert>
    <div v-if="report.row?.latest" class="columns">
      <DataView :value="report.row.latest.data" :label="`${report.name} payload`" testid="report-payload" />
      <dl class="moav-facts">
        <dt>Receipt time</dt>
        <dd data-testid="report-received"><TimeStamp :value="report.row.latest.receivedTimestamp" /></dd>
        <dt>Source time</dt>
        <dd><TimeStamp :value="report.row.latest.sourceTimestamp" missing="not provided" /></dd>
        <dt>Validity</dt>
        <dd>{{ report.row.latest.validity }}</dd>
        <dt>Delivery</dt>
        <dd>{{ inWords(report.row.delivery ?? 'unknown') }}, {{ report.row.origin }}</dd>
      </dl>
    </div>
    <LoadingState v-else message="Waiting for a report…" />
  </SectionCard>
</template>

<style scoped>
.columns {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 17rem), 1fr));
  gap: var(--moav-space-md);
  align-items: start;
}
</style>
