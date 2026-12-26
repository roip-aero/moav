<script setup lang="ts">
import { computed } from 'vue';
import { entityOptions } from '../../catalog';
import DataView from '../../components/DataView.vue';
import SectionCard from '../../components/SectionCard.vue';
import TimeStamp from '../../components/TimeStamp.vue';
import ToneChip from '../../components/ToneChip.vue';
import { formatCount } from '../../format';
import { useSessionStore } from '../../stores/session';
import ControlForm from './ControlForm.vue';
import { CONTROL_KINDS, CONTROL_LABELS } from './model';
import type { ControlKind } from './model';
import type { SourceCard } from './store';
import { useSourcesStore } from './store';

const props = defineProps<{ card: SourceCard }>();
const session = useSessionStore();
const store = useSourcesStore();

const entities = computed(() => (session.catalog ? entityOptions(session.catalog, props.card.providerId) : []));
const counted = ['attempted', 'suppressed', 'emitted', 'duplicate', 'delayed', 'malformed'] as const;

/** Controls without inputs first, so they share one line. */
const controls = computed(() =>
  [...props.card.controls].sort((a, b) => Number(!!a.fields?.length) - Number(!!b.fields?.length)),
);

function actionOf(kind: string): string {
  return CONTROL_KINDS.includes(kind as ControlKind) ? CONTROL_LABELS[kind as ControlKind] : kind;
}
</script>

<template>
  <SectionCard
    :title="card.name"
    class="source-card"
    :data-tone="card.state.tone"
    data-testid="source-card"
    :data-provider="card.providerId"
  >
    <template #status>
      <ToneChip :tone="card.state.tone" data-testid="source-state">{{ card.state.label }}</ToneChip>
    </template>
    <dl class="moav-facts">
      <dt>Provider</dt>
      <dd>{{ card.providerId }}</dd>
      <dt>Connectivity</dt>
      <dd data-testid="source-connectivity">{{ card.health?.connectivity ?? 'unknown' }}</dd>
      <dt>Activity</dt>
      <dd data-testid="source-activity">{{ card.health?.activity ?? 'unknown' }}</dd>
      <dt>Health</dt>
      <dd data-testid="source-health">{{ card.state.health }}{{ store.stale ? ' (last known)' : '' }}</dd>
      <dt>State changed</dt>
      <dd data-testid="source-changed"><TimeStamp :value="card.health?.changedAt" missing="unknown" /></dd>
      <dt>Last observation</dt>
      <dd data-testid="source-last-data" :title="card.watched ?? undefined">
        <TimeStamp :value="card.lastDataAt" missing="none yet" />
      </dd>
    </dl>
    <v-alert v-if="card.watchError" type="warning" class="mt-3" data-testid="watch-error">
      Stream not watched: {{ card.watchError }}
      <v-btn
        size="x-small"
        class="ml-2"
        :aria-label="`Watch ${card.name} again`"
        @click="store.retryWatch(card.providerId)"
      >
        Retry
      </v-btn>
    </v-alert>

    <h3 class="moav-subheading mt-4">Simulation controls</h3>
    <p v-if="!card.controls.length" class="moav-muted" data-testid="no-controls">
      This source declares no simulation controls. Its state is read-only here.
    </p>
    <div v-else class="controls">
      <ControlForm
        v-for="control in controls"
        :key="control.operation.id"
        :provider-id="card.providerId"
        :source-name="card.name"
        :control="control"
        :entities="entities"
      />
    </div>

    <template v-if="card.requests.length">
      <h3 class="moav-subheading mt-4">Latest requests</h3>
      <ul class="requests" :aria-label="`Requests to ${card.name}`">
        <li v-for="request in card.requests" :key="request.id" data-testid="request" :data-kind="request.kind">
          <span class="line">
            {{ actionOf(request.kind) }}
            <strong data-testid="request-status">{{ request.status }}</strong>
            <v-btn
              v-if="request.open && request.error"
              size="x-small"
              :aria-label="`Check the status of ${actionOf(request.kind)}`"
              @click="store.revalidate(request)"
            >
              Check status
            </v-btn>
          </span>
          <span class="d-block moav-muted" data-testid="request-identity">
            {{ [request.input, request.requestId].filter(Boolean).join(' · ') }}
          </span>
          <span v-if="request.error" class="d-block" data-testid="request-error">{{ request.error }}</span>
          <details v-if="request.result != null">
            <summary class="moav-muted">Result of {{ actionOf(request.kind).toLowerCase() }}</summary>
            <DataView :value="request.result" label="Request result" testid="request-result" />
          </details>
        </li>
      </ul>
    </template>

    <h3 class="moav-subheading mt-4">Produced by the source</h3>
    <table class="counts" data-testid="provider-counts" aria-label="Reports the source says it produced">
      <tbody v-if="card.counts">
        <tr v-for="name in counted" :key="name">
          <th scope="row">{{ name }}</th>
          <td :data-count="name">{{ formatCount(card.counts[name]) }}</td>
        </tr>
      </tbody>
      <tbody v-else>
        <tr>
          <td class="none">The source reports no production counts.</td>
        </tr>
      </tbody>
    </table>
  </SectionCard>
</template>

<style scoped>
/* The state of a source shows along the whole top of its card. */
.source-card {
  border-top: 4px solid rgb(var(--v-theme-neutral));
}

.source-card[data-tone='success'] {
  border-top-color: rgb(var(--v-theme-success));
}

.source-card[data-tone='info'] {
  border-top-color: rgb(var(--v-theme-info));
}

.source-card[data-tone='warning'] {
  border-top-color: rgb(var(--v-theme-warning));
}

.source-card[data-tone='error'] {
  border-top-color: rgb(var(--v-theme-error));
}

.controls {
  display: flex;
  flex-wrap: wrap;
  gap: var(--moav-space-sm);
  padding: 0.75rem;
  border-radius: var(--moav-radius-control);
  background: rgb(var(--v-theme-panel));
}

.requests {
  margin: 0;
  padding: 0;
  list-style: none;
  font-size: var(--moav-text-caption);
  overflow-wrap: anywhere;
}

.requests li {
  padding: var(--moav-space-xs) 0;
}

.requests li + li {
  border-top: 1px solid rgba(var(--v-border-color), var(--v-border-opacity));
}

.line {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: var(--moav-space-xs) var(--moav-space-sm);
}

.counts {
  width: 100%;
  border-collapse: collapse;
}

/* Readout tiles, three a line. */
.counts tbody {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: var(--moav-space-sm);
}

.counts tr {
  display: flex;
  flex-direction: column;
  padding: var(--moav-space-xs) var(--moav-space-sm);
  border-radius: var(--moav-radius-control);
  background: rgb(var(--v-theme-panel));
}

.counts th {
  font-size: var(--moav-text-caption);
  font-weight: 400;
  text-align: left;
  text-transform: capitalize;
  color: rgba(var(--v-theme-on-surface), var(--v-medium-emphasis-opacity));
}

.counts td {
  font-family: var(--moav-font-display);
  font-size: 1.375rem;
  font-variant-numeric: tabular-nums;
  font-weight: 600;
  line-height: 1.2;
}

.counts tr:has(.none) {
  grid-column: 1 / -1;
}

.counts .none {
  font-family: var(--moav-font-text);
  font-size: var(--moav-text-caption);
  font-weight: 400;
}
</style>
