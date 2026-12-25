<script setup lang="ts">
import { computed } from 'vue';
import ScrollArea from '../../components/ScrollArea.vue';
import TimeStamp from '../../components/TimeStamp.vue';
import ToneChip from '../../components/ToneChip.vue';
import { formatValue, inWords } from '../../format';
import type { Selected } from './selection';
import { STATUS_LOOKS } from './status';
import { useMoavStore } from './store';
import type { SignalRow } from './store';

const store = useMoavStore();

const rows = computed(() =>
  store.selections
    .filter((s): s is Selected & { kind: 'signal' } => s.kind === 'signal')
    .map((selected) => {
      const about = store.describe(selected);
      const row: SignalRow | undefined = store.data.signals.get(selected.id);
      const latest = row?.latest;
      return {
        ...about,
        id: selected.id,
        key: selected.key,
        row,
        latest,
        look: STATUS_LOOKS[row?.status ?? 'subscribing'],
        // The unit has its own element; the value is shown exactly as received.
        value: latest ? formatValue(latest, undefined) : '',
      };
    }),
);
</script>

<template>
  <ScrollArea label="Current values">
    <table class="moav-table">
      <thead>
        <tr>
          <th scope="col">Signal</th>
          <th scope="col" class="number">Value</th>
          <th scope="col">Status</th>
          <th scope="col">Quality</th>
          <th scope="col">Source time</th>
          <th scope="col">Receipt time</th>
          <th scope="col">Delivery</th>
          <th scope="col"><span class="d-sr-only">Actions</span></th>
        </tr>
      </thead>
      <tbody>
        <tr
          v-for="stream in rows"
          :key="stream.id"
          data-testid="stream-row"
          :data-provider="stream.key.providerId"
          :data-entity="stream.key.entityId ?? ''"
          :data-signal="stream.key.signalId"
        >
          <th scope="row" class="signal">
            <span class="name">{{ stream.name }}</span>
            <span class="moav-muted origin">{{ [stream.source, stream.entity].filter(Boolean).join(', ') }}</span>
          </th>
          <td class="number">
            <strong data-testid="value">{{ stream.value }}</strong>{{ ' '
            }}<span class="moav-muted" data-testid="unit">{{ stream.unit ?? '' }}</span>
          </td>
          <td>
            <ToneChip :tone="stream.look.tone" data-testid="stream-status">{{ stream.look.label }}</ToneChip>
            <span v-if="stream.latest?.flags.length" class="d-block">
              {{ stream.latest.flags.map(inWords).join(', ') }}
            </span>
            <span v-if="stream.row?.notice" class="d-block text-warning" data-testid="stream-notice">
              {{ stream.row.notice }}
            </span>
            <span v-if="stream.row?.error" class="d-block text-error" data-testid="stream-error">
              {{ stream.row.error }}
              <v-btn size="x-small" @click="store.retry(stream.id)">Resubscribe</v-btn>
            </span>
          </td>
          <td class="quality">
            <span data-testid="validity" :class="{ 'text-error': stream.latest?.validity === 'invalid' }">{{
              stream.latest?.validity
            }}</span>
            <span data-testid="availability">{{ stream.latest?.availability }}</span>
            <span data-testid="freshness" :class="{ 'text-warning': stream.row?.freshness === 'stale' }">{{
              inWords(stream.row?.freshness ?? '')
            }}</span>
          </td>
          <td data-testid="source-timestamp">
            <TimeStamp v-if="stream.latest" :value="stream.latest.sourceTimestamp" time-only missing="not provided" />
          </td>
          <td data-testid="received-timestamp">
            <TimeStamp v-if="stream.latest" :value="stream.latest.receivedTimestamp" time-only />
          </td>
          <td data-testid="delivery">
            {{ inWords(stream.row?.delivery ?? '') }}
            <span v-if="stream.row?.origin" class="moav-muted d-block">{{ stream.row.origin }}</span>
          </td>
          <td>
            <v-btn
              size="x-small"
              :aria-label="`Remove ${stream.source} ${stream.entity} ${stream.name}`"
              data-testid="remove-stream"
              @click="store.remove(stream.id)"
            >
              Remove
            </v-btn>
          </td>
        </tr>
      </tbody>
    </table>
  </ScrollArea>
</template>

<style scoped>
.name {
  display: block;
  font-weight: 600;
}

.origin,
.quality {
  white-space: nowrap;
}

.quality span + span::before {
  content: ', ';
}
</style>
