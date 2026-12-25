<script setup lang="ts">
import { onScopeDispose, ref } from 'vue';
import EmptyState from '../../components/EmptyState.vue';
import ErrorState from '../../components/ErrorState.vue';
import LoadingState from '../../components/LoadingState.vue';
import { useSessionStore } from '../../stores/session';
import DiscoveryTree from './DiscoveryTree.vue';
import ReportPanel from './ReportPanel.vue';
import { MAX_SIGNAL_STREAMS } from './selection';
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
</script>

<template>
  <v-card class="mb-4">
    <v-card-title class="d-flex align-center">
      Discover
      <v-chip v-if="session.catalog" class="ml-auto" size="small" data-testid="catalog-revision">
        catalog {{ session.catalog.revision }}
      </v-chip>
    </v-card-title>
    <v-card-text>
      <ErrorState
        v-if="session.catalogError"
        :message="`Catalog unavailable: ${session.catalogError}`"
        class="mb-3"
        data-testid="catalog-error"
        @retry="session.retryCatalog()"
      />
      <v-alert
        v-if="session.connectionError"
        type="warning"
        variant="tonal"
        class="mb-3"
        data-testid="connection-error"
      >
        {{ session.connectionError }}
      </v-alert>
      <LoadingState
        v-if="!session.catalog && !session.catalogError"
        message="Loading the catalog…"
        data-testid="catalog-loading"
      />
      <template v-else-if="session.catalog">
        <EmptyState
          v-if="!session.catalog.sources.length && !session.catalog.signals.length"
          message="The catalog declares no sources."
          data-testid="catalog-empty"
        />
        <DiscoveryTree v-else :catalog="session.catalog" />
      </template>
    </v-card-text>
  </v-card>

  <v-alert v-if="store.notice" type="info" variant="tonal" class="mb-4" data-testid="selection-notice">
    {{ store.notice }}
  </v-alert>
  <v-alert v-if="store.refusal" type="warning" variant="tonal" class="mb-4" data-testid="selection-refusal">
    {{ store.refusal }}
  </v-alert>

  <v-card>
    <v-card-title class="d-flex align-center flex-wrap ga-2">
      Live
      <span class="text-body-2 text-medium-emphasis" data-testid="selection-count">
        {{ store.signalCount }} of {{ MAX_SIGNAL_STREAMS }} numeric streams
      </span>
      <v-btn
        class="ml-auto"
        size="small"
        variant="outlined"
        :disabled="!store.signalCount"
        data-testid="investigate"
        @click="investigate"
      >
        Investigate in history
      </v-btn>
      <v-btn
        size="small"
        variant="text"
        :disabled="!store.selections.length"
        data-testid="remove-all"
        @click="store.removeAll()"
      >
        Remove all
      </v-btn>
    </v-card-title>
    <v-card-text>
      <EmptyState
        v-if="!store.selections.length"
        message="Pick a source's signal or report in the tree above to see live values."
        data-testid="no-stream"
      />
      <template v-else>
        <p v-if="sent" class="text-body-2" role="status">The selection and visible interval were handed to history.</p>
        <p class="text-body-2 text-medium-emphasis">
          The last {{ minutes }} minutes, at most {{ WINDOW_LIMITS.perStream.toLocaleString('en') }} observations per
          stream and {{ WINDOW_LIMITS.total.toLocaleString('en') }} in total. A break in a line is a gap; nothing is
          interpolated.
        </p>
        <v-alert v-if="store.data.truncated" type="warning" variant="tonal" class="mb-3" data-testid="truncation">
          {{ store.data.truncated.toLocaleString('en') }} older observations were discarded to stay within the limits,
          so some lines start later than the window.
        </v-alert>
        <UnitChart
          v-for="chart in store.data.charts"
          :key="chart.key"
          :chart="chart"
          :from="store.data.from"
          :to="store.data.to"
        />
        <StreamTable v-if="store.signalCount" class="mb-4" />
        <ReportPanel />
      </template>
    </v-card-text>
  </v-card>
</template>
