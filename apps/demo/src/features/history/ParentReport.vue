<script setup lang="ts">
import { computed } from 'vue';
import LoadingState from '../../components/LoadingState.vue';
import { useSessionStore } from '../../stores/session';
import FailureState from './FailureState.vue';
import FlagList from './FlagList.vue';
import { exactJson, valueText } from './model';
import { useHistoryStore } from './store';

const session = useSessionStore();
const store = useHistoryStore();

const report = computed(() => store.parent?.data?.item.report);
const older = computed(
  () => session.catalogRevision !== null && report.value?.catalogRevision !== session.catalogRevision,
);
</script>

<template>
  <v-card v-if="store.parent" data-testid="history-parent">
    <v-card-title class="d-flex align-center">
      Parent report
      <v-btn class="ml-auto" variant="text" size="small" @click="store.closeParent()">Close</v-btn>
    </v-card-title>
    <v-card-text>
      <LoadingState v-if="store.parent.loading" />
      <FailureState
        v-else-if="store.parent.failure"
        :failure="store.parent.failure"
        @retry="store.openParent(store.parent.ref)"
      />
      <template v-else-if="store.parent.data && report">
        <p v-if="older" class="mb-2" data-testid="history-parent-older">
          Recorded under an earlier catalog revision; shown with the definition and schema of that time.
        </p>
        <dl class="history-facts">
          <dt>Provider</dt>
          <dd data-testid="history-parent-provider">{{ report.providerId }}</dd>
          <dt>Entity</dt>
          <dd>{{ report.entityId ?? 'none' }}</dd>
          <dt>Report</dt>
          <dd>{{ store.parent.data.definition.displayName }} ({{ report.reportId }})</dd>
          <dt>Catalog revision</dt>
          <dd data-testid="history-parent-catalog">{{ report.catalogRevision }}</dd>
          <dt>Schema revision</dt>
          <dd data-testid="history-parent-schema">
            {{ store.parent.data.schema.schemaId }} version {{ store.parent.data.schema.version }}
          </dd>
          <dt>Source time</dt>
          <dd>{{ report.sourceTimestamp ?? 'not supplied' }}</dd>
          <dt>Receipt time</dt>
          <dd data-testid="history-parent-received">{{ report.receivedTimestamp }}</dd>
          <dt>Flags</dt>
          <dd><FlagList :flags="report.flags" :validity="report.validity" /></dd>
        </dl>
        <h3 class="text-subtitle-1 mt-3">Signals</h3>
        <ul class="ml-4">
          <li v-for="signal in store.parent.data.item.signals" :key="signal.signalId">
            {{ signal.signalId }}: {{ valueText(signal) }}
            <FlagList :flags="signal.flags" :validity="signal.validity" />
          </li>
        </ul>
        <h3 class="text-subtitle-1 mt-3">Payload</h3>
        <pre class="history-json" data-testid="history-parent-payload">{{ exactJson(report.data) }}</pre>
        <details>
          <summary>Schema</summary>
          <pre class="history-json">{{ exactJson(store.parent.data.schema.schema) }}</pre>
        </details>
      </template>
    </v-card-text>
  </v-card>
</template>

<style scoped>
.history-facts {
  display: grid;
  grid-template-columns: max-content 1fr;
  gap: var(--moav-space-xs) var(--moav-space-md);
  overflow-wrap: anywhere;
}
.history-json {
  max-height: 20rem;
  overflow: auto;
}
</style>
