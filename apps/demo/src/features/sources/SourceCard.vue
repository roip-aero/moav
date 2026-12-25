<script setup lang="ts">
import { computed } from 'vue';
import { entityOptions } from '../../catalog';
import { formatLocalTime } from '../../format';
import { useSessionStore } from '../../stores/session';
import ControlForm from './ControlForm.vue';
import type { SourceCard } from './store';
import { useSourcesStore } from './store';

const props = defineProps<{ card: SourceCard }>();
const session = useSessionStore();
const store = useSourcesStore();

const entities = computed(() => (session.catalog ? entityOptions(session.catalog, props.card.providerId) : []));
const counted = ['attempted', 'suppressed', 'emitted', 'duplicate', 'delayed', 'malformed'] as const;
const classified = [
  ['accepted', 'Accepted'],
  ['rejected', 'Rejected'],
  ['duplicates', 'Duplicates'],
  ['identityConflicts', 'Identity conflicts'],
  ['outOfOrder', 'Out of order'],
  ['duplicateWindowEvictions', 'Duplicate window evictions'],
] as const;
</script>

<template>
  <v-card variant="outlined" class="mb-4" data-testid="source-card" :data-provider="card.providerId">
    <v-card-title class="d-flex flex-wrap align-center ga-2">
      {{ card.name }}
      <v-chip :color="card.state.tone" variant="tonal" size="small" data-testid="source-state">
        {{ card.state.label }}
      </v-chip>
      <span class="text-caption text-medium-emphasis">{{ card.providerId }}</span>
    </v-card-title>
    <v-card-text>
      <dl class="moav-facts">
        <dt>Connectivity</dt>
        <dd data-testid="source-connectivity">{{ card.health?.connectivity ?? 'unknown' }}</dd>
        <dt>Activity</dt>
        <dd data-testid="source-activity">{{ card.health?.activity ?? 'unknown' }}</dd>
        <dt>Health</dt>
        <dd data-testid="source-health">{{ card.state.health }}{{ store.stale ? ' (last known)' : '' }}</dd>
        <dt>State changed</dt>
        <dd data-testid="source-changed" :title="card.health?.changedAt">
          {{ formatLocalTime(card.health?.changedAt) || '—' }}
        </dd>
        <dt>Last observation</dt>
        <dd data-testid="source-last-data" :title="card.watched ?? undefined">{{ card.lastDataAt ?? 'none yet' }}</dd>
      </dl>
      <p v-if="card.watchError" class="text-error">Stream not watched: {{ card.watchError }}</p>

      <h3 class="moav-heading">Controls for {{ card.name }}</h3>
      <p v-if="!card.controls.length" class="text-medium-emphasis" data-testid="no-controls">
        This source declares no simulation controls. Its state is read-only here.
      </p>
      <div v-else class="moav-controls">
        <ControlForm
          v-for="control in card.controls"
          :key="control.operation.id"
          :provider-id="card.providerId"
          :source-name="card.name"
          :control="control"
          :entities="entities"
        />
      </div>

      <ul v-if="card.requests.length" class="moav-requests" :aria-label="`Requests to ${card.name}`">
        <li v-for="request in card.requests" :key="request.id" data-testid="request" :data-kind="request.kind">
          {{ request.kind }} → {{ card.name }}:
          <strong data-testid="request-status">{{ request.status }}</strong>
          <span v-if="request.requestId" class="text-caption text-medium-emphasis"> {{ request.requestId }}</span>
          <span v-if="request.error" class="text-error" data-testid="request-error"> {{ request.error }}</span>
          <v-btn v-if="request.open && request.error" size="small" variant="text" @click="store.revalidate(request)">
            Check status
          </v-btn>
          <pre v-if="request.result != null" data-testid="request-result">{{ JSON.stringify(request.result) }}</pre>
        </li>
      </ul>

      <div class="moav-counts">
        <table data-testid="provider-counts">
          <caption>
            Produced by the source (reported by the provider)
          </caption>
          <tbody v-if="card.counts">
            <tr v-for="name in counted" :key="name">
              <th scope="row">{{ name }}</th>
              <td :data-count="name">{{ card.counts[name] }}</td>
            </tr>
          </tbody>
          <tbody v-else>
            <tr>
              <td>The source reports no production counts.</td>
            </tr>
          </tbody>
        </table>
        <table data-testid="gateway-counts">
          <caption>
            Classified by the gateway (all sources together)
          </caption>
          <tbody v-if="store.gatewayCounts">
            <tr v-for="[name, label] in classified" :key="name">
              <th scope="row">{{ label }}</th>
              <td :data-count="name">{{ store.gatewayCounts[name] }}</td>
            </tr>
          </tbody>
          <tbody v-else>
            <tr>
              <td>Not read yet.</td>
            </tr>
          </tbody>
        </table>
      </div>
    </v-card-text>
  </v-card>
</template>

<style scoped>
.moav-facts {
  display: grid;
  grid-template-columns: max-content 1fr;
  gap: var(--moav-space-xs) var(--moav-space-md);
}

.moav-facts dd {
  overflow-wrap: anywhere;
}

.moav-heading {
  font-size: var(--moav-text-body);
  margin: var(--moav-space-md) 0 var(--moav-space-sm);
}

.moav-controls {
  display: flex;
  flex-direction: column;
  gap: var(--moav-space-sm);
}

.moav-requests {
  list-style: none;
  padding: 0;
  margin-top: var(--moav-space-sm);
  overflow-wrap: anywhere;
}

.moav-requests pre {
  max-height: 8rem;
  overflow: auto;
  white-space: pre-wrap;
  font-size: var(--moav-text-caption);
}

.moav-counts {
  display: flex;
  flex-wrap: wrap;
  gap: var(--moav-space-lg);
  margin-top: var(--moav-space-md);
}

.moav-counts caption {
  text-align: left;
  font-weight: 600;
}

.moav-counts th {
  text-align: left;
  font-weight: 400;
  padding-right: var(--moav-space-md);
}

.moav-counts td {
  text-align: right;
}
</style>
