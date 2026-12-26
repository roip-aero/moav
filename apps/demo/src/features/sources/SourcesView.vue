<script setup lang="ts">
import { computed, onMounted, onUnmounted } from 'vue';
import EmptyState from '../../components/EmptyState.vue';
import ErrorState from '../../components/ErrorState.vue';
import LiveAnnouncer from '../../components/LiveAnnouncer.vue';
import LoadingState from '../../components/LoadingState.vue';
import PageHeader from '../../components/PageHeader.vue';
import ScrollArea from '../../components/ScrollArea.vue';
import SectionCard from '../../components/SectionCard.vue';
import TimeStamp from '../../components/TimeStamp.vue';
import { formatClock, formatCount } from '../../format';
import { useSessionStore } from '../../stores/session';
import SourceCard from './SourceCard.vue';
import { useSourcesStore } from './store';

const session = useSessionStore();
const store = useSourcesStore();

onMounted(() => store.activate());
onUnmounted(() => void store.deactivate());

const classified = [
  ['accepted', 'Accepted'],
  ['rejected', 'Rejected'],
  ['duplicates', 'Duplicates'],
  ['identityConflicts', 'Identity conflicts'],
  ['outOfOrder', 'Out of order'],
  ['duplicateWindowEvictions', 'Duplicate window evictions'],
] as const;

const announcement = computed(() => store.cards.map((c) => `${c.name}: ${c.state.label}.`).join(' '));
</script>

<template>
  <PageHeader
    title="Sources"
    description="See the state of each source on its own, steer its simulation, and read what happened to the connection."
  />
  <LiveAnnouncer :message="announcement" />
  <ErrorState
    v-if="!session.catalog && session.catalogError"
    :message="`Catalog unavailable: ${session.catalogError}`"
    data-testid="catalog-error"
    @retry="session.retryCatalog()"
  />
  <LoadingState v-else-if="!session.catalog" message="Loading the sources…" data-testid="catalog-loading" />
  <EmptyState
    v-else-if="!store.cards.length"
    title="No sources"
    message="The catalog declares no sources. Configure a provider on the gateway, then reload the catalog."
    data-testid="sources-empty"
  >
    <v-btn size="small" @click="session.retryCatalog()">Reload catalog</v-btn>
  </EmptyState>
  <template v-else>
    <v-alert v-if="store.pollError" type="warning" class="mb-4" data-testid="poll-error">
      Status could not be read: {{ store.pollError }}. It is read again every two seconds.
    </v-alert>
    <div class="cards">
      <SourceCard v-for="card in store.cards" :key="card.providerId" :card="card" />
    </div>

    <div class="below">
      <SectionCard title="Classified by the gateway">
        <p class="moav-muted moav-caption mb-2">Reports of all sources together, since the gateway started.</p>
        <table class="moav-table" data-testid="gateway-counts" aria-label="Reports classified by the gateway">
          <tbody v-if="store.gatewayCounts">
            <tr v-for="[name, label] in classified" :key="name">
              <th scope="row">{{ label }}</th>
              <td class="number" :data-count="name">{{ formatCount(store.gatewayCounts[name]) }}</td>
            </tr>
          </tbody>
          <tbody v-else>
            <tr>
              <td>Not read yet.</td>
            </tr>
          </tbody>
        </table>
      </SectionCard>
      <SectionCard title="Connection timeline" note="Newest first">
        <p class="moav-muted moav-caption mb-2" data-testid="timeline-coverage">
          Recorded since the application started at {{ formatClock(Date.parse(store.since)) }}. Backfills are seen only
          for streams subscribed by Live or Sources while one of them is open.
        </p>
        <EmptyState
          v-if="!store.timeline.length"
          title="Nothing recorded"
          message="Lost connections, source state changes, backfills and gaps are listed here as they happen."
          data-testid="timeline-empty"
        />
        <ScrollArea v-else label="Connection timeline" max-height="20rem">
          <ol class="timeline">
            <li
              v-for="entry in store.timeline"
              :key="entry.id"
              data-testid="timeline-entry"
              :data-kind="entry.kind"
              :data-source="entry.source ?? ''"
            >
              <TimeStamp class="moav-muted" :value="entry.at" time-only />
              <strong>{{ entry.kind }}</strong>
              <span>{{ entry.source ?? 'Client connection' }}: {{ entry.text }}</span>
            </li>
          </ol>
        </ScrollArea>
      </SectionCard>
    </div>
  </template>
</template>

<style scoped>
.cards {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 22rem), 1fr));
  gap: var(--moav-space-md);
  align-items: start;
}

.below {
  display: grid;
  gap: var(--moav-space-md);
  align-items: start;
  margin-top: var(--moav-space-md);
}

.timeline {
  margin: 0;
  padding: 0;
  list-style: none;
  font-size: var(--moav-text-caption);
}

.timeline li {
  display: grid;
  grid-template-columns: max-content 6rem minmax(0, 1fr);
  gap: var(--moav-space-sm);
  padding: var(--moav-space-xs) 0;
  overflow-wrap: anywhere;
}

.timeline strong {
  padding-left: var(--moav-space-sm);
  border-left: 4px solid rgb(var(--v-theme-neutral));
}

.timeline li[data-kind='disconnect'] strong {
  border-left-color: rgb(var(--v-theme-error));
}

.timeline li[data-kind='reconnect'] strong {
  border-left-color: rgb(var(--v-theme-success));
}

.timeline li[data-kind='backfill'] strong {
  border-left-color: rgb(var(--v-theme-info));
}

.timeline li[data-kind='gap'] strong {
  border-left-color: rgb(var(--v-theme-warning));
}

.timeline li + li {
  border-top: 1px solid rgba(var(--v-border-color), var(--v-border-opacity));
}

@media (max-width: 599px) {
  .timeline li {
    grid-template-columns: max-content minmax(0, 1fr);
  }

  .timeline li span {
    grid-column: 1 / -1;
  }
}

@media (min-width: 1200px) {
  .below {
    grid-template-columns: 22rem minmax(0, 1fr);
  }
}
</style>
