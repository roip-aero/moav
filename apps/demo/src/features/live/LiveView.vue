<script setup lang="ts">
import { computed, onScopeDispose, ref } from 'vue';
import EmptyState from '../../components/EmptyState.vue';
import ErrorState from '../../components/ErrorState.vue';
import LiveAnnouncer from '../../components/LiveAnnouncer.vue';
import LoadingState from '../../components/LoadingState.vue';
import PageHeader from '../../components/PageHeader.vue';
import SectionCard from '../../components/SectionCard.vue';
import { formatCount } from '../../format';
import { useSessionStore } from '../../stores/session';
import DiscoveryTree from './DiscoveryTree.vue';
import ReportPanel from './ReportPanel.vue';
import { MAX_SIGNAL_STREAMS } from './selection';
import { interruptionText, statusSummary } from './status';
import { useMoavStore } from './store';
import StreamTable from './StreamTable.vue';
import UnitChart from './UnitChart.vue';
import { WINDOW_LIMITS } from './window';

const session = useSessionStore();
const store = useMoavStore();

// This view owns the subscriptions: they live exactly as long as the workspace is on screen.
store.activate();
onScopeDispose(() => void store.deactivate());

const sent = ref(false);
function investigate(): void {
  sent.value = store.investigate();
}

const minutes = WINDOW_LIMITS.durationMs / 60_000;
const statuses = computed(() =>
  store.selections.map((s) => ({
    name: store.describe(s).name,
    status: (store.data.signals.get(s.id) ?? store.data.reports.get(s.id))?.status ?? 'subscribing',
  })),
);
const degraded = computed(() => interruptionText(statuses.value.map((s) => s.status)));
const announcement = computed(() => statusSummary(statuses.value));
</script>

<template>
  <PageHeader
    title="Live"
    description="Subscribe to any signal or report the sources declare, and compare them as they arrive."
  >
    <template #actions>
      <v-btn
        color="primary"
        variant="flat"
        :disabled="!store.signalCount"
        data-testid="investigate"
        @click="investigate"
      >
        Investigate in history
      </v-btn>
      <v-btn :disabled="!store.selections.length" data-testid="remove-all" @click="store.removeAll()">Remove all</v-btn>
    </template>
  </PageHeader>
  <LiveAnnouncer :message="announcement" />

  <v-alert v-if="session.connectionError" type="warning" class="mb-4" data-testid="connection-error">
    {{ session.connectionError }}
  </v-alert>
  <v-alert
    v-if="store.notice"
    type="info"
    class="mb-4"
    closable
    data-testid="selection-notice"
    @click:close="store.dismissNotice()"
  >
    {{ store.notice }}
  </v-alert>
  <v-alert v-if="store.refusal" type="warning" role="alert" class="mb-4" data-testid="selection-refusal">
    {{ store.refusal }}
  </v-alert>

  <div class="layout">
    <SectionCard title="Discover" class="discover">
      <ErrorState
        v-if="session.catalogError"
        :message="`Catalog unavailable: ${session.catalogError}`"
        class="mb-3"
        data-testid="catalog-error"
        @retry="session.retryCatalog()"
      />
      <LoadingState
        v-if="!session.catalog && !session.catalogError"
        message="Loading the catalog…"
        data-testid="catalog-loading"
      />
      <template v-else-if="session.catalog">
        <EmptyState
          v-if="!session.catalog.sources.length && !session.catalog.signals.length"
          title="No sources"
          message="The catalog declares no sources. Configure a provider on the gateway, then reload the catalog."
          data-testid="catalog-empty"
        >
          <v-btn size="small" @click="session.retryCatalog()">Reload catalog</v-btn>
        </EmptyState>
        <DiscoveryTree v-else :catalog="session.catalog" />
      </template>
    </SectionCard>

    <div class="streams">
      <v-alert v-if="degraded" type="warning" data-testid="live-degraded">{{ degraded }}</v-alert>
      <v-alert v-if="store.data.truncated" type="warning" data-testid="truncation">
        {{ formatCount(store.data.truncated) }} older observations were discarded to stay within the limits, so some
        lines start later than the window.
      </v-alert>
      <SectionCard title="Signals">
        <template #status>
          <span class="moav-muted moav-caption" data-testid="selection-count">
            {{ store.signalCount }} of {{ MAX_SIGNAL_STREAMS }} numeric streams
          </span>
        </template>
        <EmptyState
          v-if="!store.selections.length"
          title="Nothing selected"
          message="Pick a source's signal or report under Discover to see live values."
          data-testid="no-stream"
        />
        <EmptyState
          v-else-if="!store.signalCount"
          title="No signals selected"
          message="Only a report is selected. Pick a numeric signal to chart it."
        />
        <template v-else>
          <p v-if="sent" role="status">The selection and visible interval were handed to history.</p>
          <UnitChart
            v-for="chart in store.data.charts"
            :key="chart.key"
            :chart="chart"
            :from="store.data.from"
            :to="store.data.to"
          />
          <StreamTable />
          <p class="limits moav-muted moav-caption">
            Shows the last {{ minutes }} minutes, up to {{ formatCount(WINDOW_LIMITS.perStream) }} observations per
            stream. A break in a line is a gap. Nothing is interpolated.
          </p>
        </template>
      </SectionCard>
      <ReportPanel />
    </div>
  </div>
</template>

<style scoped>
.layout {
  display: grid;
  gap: var(--moav-space-md);
  align-items: start;
}

.streams {
  display: grid;
  gap: var(--moav-space-md);
  min-width: 0;
}

.limits {
  margin: var(--moav-space-sm) 0 0;
}

@media (min-width: 1200px) {
  .layout {
    grid-template-columns: 19rem minmax(0, 1fr);
  }
}
</style>
