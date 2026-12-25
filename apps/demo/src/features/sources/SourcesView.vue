<script setup lang="ts">
import { onMounted, onUnmounted } from 'vue';
import DegradedBanner from '../../components/DegradedBanner.vue';
import ErrorState from '../../components/ErrorState.vue';
import LoadingState from '../../components/LoadingState.vue';
import { useSessionStore } from '../../stores/session';
import SourceCard from './SourceCard.vue';
import { useSourcesStore } from './store';

const session = useSessionStore();
const store = useSourcesStore();

onMounted(() => store.activate());
onUnmounted(() => void store.deactivate());
</script>

<template>
  <ErrorState
    v-if="!session.catalog && session.catalogError"
    :message="`Catalog unavailable: ${session.catalogError}`"
    data-testid="catalog-error"
    @retry="session.retryCatalog()"
  />
  <LoadingState v-else-if="!session.catalog" />
  <template v-else>
    <DegradedBanner v-if="store.banner" :message="store.banner" class="mb-4" data-testid="sources-banner" />
    <p v-if="store.pollError" class="text-error mb-2">Status could not be read: {{ store.pollError }}</p>
    <SourceCard v-for="card in store.cards" :key="card.providerId" :card="card" />

    <section aria-labelledby="timeline-title">
      <h2 id="timeline-title" class="text-h6">Connection timeline</h2>
      <p v-if="!store.timeline.length" class="text-medium-emphasis">
        No interruption yet. Newest entries appear first.
      </p>
      <ol class="moav-timeline">
        <li
          v-for="entry in store.timeline"
          :key="entry.id"
          data-testid="timeline-entry"
          :data-kind="entry.kind"
          :data-source="entry.source ?? ''"
        >
          <time :datetime="entry.at">{{ entry.at }}</time>
          <strong>{{ entry.kind }}</strong>
          <span>{{ entry.source ?? 'Client connection' }}: {{ entry.text }}</span>
        </li>
      </ol>
    </section>
  </template>
</template>

<style scoped>
.moav-timeline {
  list-style: none;
  padding: 0;
  font-size: var(--moav-text-caption);
}

.moav-timeline li {
  display: flex;
  flex-wrap: wrap;
  gap: var(--moav-space-sm);
  overflow-wrap: anywhere;
}
</style>
