<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue';
import DataView from '../../components/DataView.vue';
import LoadingState from '../../components/LoadingState.vue';
import ScrollArea from '../../components/ScrollArea.vue';
import SectionCard from '../../components/SectionCard.vue';
import TimeStamp from '../../components/TimeStamp.vue';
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

// The report opens below the table it was opened from: bring it into view and move the keyboard there.
interface CardElement {
  scrollIntoView(options: { block: 'nearest' | 'start' }): void;
  querySelector(selector: string): { focus(options: { preventScroll: boolean }): void } | null;
  contains(other: unknown): boolean;
}
const card = ref<{ $el: CardElement } | null>(null);

// The button the report was opened from gets the focus back when the report is closed.
interface Opener {
  readonly isConnected: boolean;
  focus(): void;
}
const focused = (): Opener | null =>
  (globalThis as unknown as { document?: { activeElement: Opener | null } }).document?.activeElement ?? null;
let opener = focused();
watch(
  () => store.parent?.ref,
  () => {
    const element = focused();
    if (element && !card.value?.$el.contains(element)) opener = element;
  },
  { flush: 'sync' },
);
function close(): void {
  const back = opener;
  store.closeParent();
  void nextTick(() => {
    if (back?.isConnected) back.focus();
  });
}

watch(
  () => store.parent?.data,
  (data) => {
    if (!data || !card.value) return;
    card.value.$el.querySelector('h2')?.focus({ preventScroll: true });
    card.value.$el.scrollIntoView({ block: 'nearest' });
  },
  { flush: 'post' },
);
</script>

<template>
  <SectionCard v-if="store.parent" ref="card" title="Original report" class="parent" data-testid="history-parent">
    <template #actions>
      <v-btn size="x-small" aria-label="Close the original report" @click="close()">Close</v-btn>
    </template>
    <LoadingState v-if="store.parent.loading" message="Reading the report…" />
    <FailureState
      v-else-if="store.parent.failure"
      :failure="store.parent.failure"
      @retry="store.openParent(store.parent.ref)"
    />
    <template v-else-if="store.parent.data && report">
      <p v-if="older" class="mb-2" data-testid="history-parent-older">
        Recorded under an earlier catalog revision; shown with the definition and schema of that time.
      </p>
      <div class="columns">
        <dl class="moav-facts">
          <dt>Report</dt>
          <dd>{{ store.parent.data.definition.displayName }} ({{ report.reportId }})</dd>
          <dt>Provider</dt>
          <dd data-testid="history-parent-provider">{{ report.providerId }}</dd>
          <dt>Entity</dt>
          <dd>{{ report.entityId ?? 'none' }}</dd>
          <dt>Source time</dt>
          <dd><TimeStamp :value="report.sourceTimestamp" missing="not provided" /></dd>
          <dt>Receipt time</dt>
          <dd data-testid="history-parent-received"><TimeStamp :value="report.receivedTimestamp" /></dd>
          <dt>Flags</dt>
          <dd><FlagList :flags="report.flags" :validity="report.validity" /></dd>
          <dt>Schema</dt>
          <dd data-testid="history-parent-schema">
            {{ store.parent.data.schema.schemaId }} version {{ store.parent.data.schema.version }}
          </dd>
          <dt>Catalog revision</dt>
          <dd data-testid="history-parent-catalog" :title="report.catalogRevision">
            <code>{{ report.catalogRevision.slice(0, 12) }}</code>
          </dd>
        </dl>
        <div>
          <h3 class="moav-subheading">Payload</h3>
          <DataView :value="report.data" label="Report payload" testid="history-parent-payload" />
        </div>
      </div>
      <h3 class="moav-subheading mt-4">Signals taken from it</h3>
      <ScrollArea label="Signals of the report">
        <table class="moav-table">
          <thead>
            <tr>
              <th scope="col">Signal</th>
              <th scope="col">Value</th>
              <th scope="col">Flags</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="signal in store.parent.data.item.signals" :key="signal.signalId">
              <th scope="row">{{ signal.signalId }}</th>
              <td>{{ valueText(signal) }}</td>
              <td><FlagList :flags="signal.flags" :validity="signal.validity" /></td>
            </tr>
          </tbody>
        </table>
      </ScrollArea>
      <details class="mt-3">
        <summary class="moav-muted moav-caption">Show the schema</summary>
        <pre class="schema" tabindex="0" aria-label="Report schema">{{
          exactJson(store.parent.data.schema.schema)
        }}</pre>
      </details>
    </template>
  </SectionCard>
</template>

<style scoped>
.parent {
  scroll-margin: 4.5rem 0 var(--moav-space-md);
}

.columns {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 18rem), 1fr));
  gap: var(--moav-space-md) var(--moav-space-lg);
  align-items: start;
}

.schema {
  max-height: 20rem;
  overflow: auto;
}
</style>
