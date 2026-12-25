<script setup lang="ts">
import { computed } from 'vue';
import { formatValue } from '../../format';
import type { Selected } from './selection';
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
        // The unit has its own column; the value is shown exactly as received.
        value: latest ? formatValue(latest, undefined) : '',
      };
    }),
);
</script>

<template>
  <v-table density="compact">
    <thead>
      <tr>
        <th scope="col">Source</th>
        <th scope="col">Entity</th>
        <th scope="col">Signal</th>
        <th scope="col">Value</th>
        <th scope="col">Unit</th>
        <th scope="col">Status</th>
        <th scope="col"><span class="d-sr-only">Actions</span></th>
        <th scope="col">Validity</th>
        <th scope="col">Availability</th>
        <th scope="col">Freshness</th>
        <th scope="col">Source time</th>
        <th scope="col">Receipt time</th>
        <th scope="col">Delivery</th>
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
        <td>{{ stream.source }}</td>
        <td>{{ stream.entity }}</td>
        <th scope="row">{{ stream.name }}</th>
        <td>
          <code data-testid="value">{{ stream.value }}</code>
        </td>
        <td data-testid="unit">{{ stream.unit ?? '' }}</td>
        <td>
          <span data-testid="stream-status">{{ stream.row?.status ?? 'subscribing' }}</span>
          <span v-if="stream.latest?.flags.length" class="d-block">flags: {{ stream.latest.flags.join(', ') }}</span>
          <span v-if="stream.row?.notice" class="d-block text-warning" data-testid="stream-notice">
            {{ stream.row.notice }}
          </span>
          <span v-if="stream.row?.error" class="d-block text-error" data-testid="stream-error">
            {{ stream.row.error }}
            <v-btn size="x-small" variant="text" @click="store.retry(stream.id)">Resubscribe</v-btn>
          </span>
        </td>
        <td>
          <v-btn
            size="x-small"
            variant="text"
            :aria-label="`Remove ${stream.source} ${stream.entity} ${stream.name}`"
            data-testid="remove-stream"
            @click="store.remove(stream.id)"
          >
            Remove
          </v-btn>
        </td>
        <td data-testid="validity">{{ stream.latest?.validity }}</td>
        <td data-testid="availability">{{ stream.latest?.availability }}</td>
        <td data-testid="freshness">{{ stream.row?.freshness }}</td>
        <td data-testid="source-timestamp">
          {{ stream.latest ? (stream.latest.sourceTimestamp ?? '(not provided)') : '' }}
        </td>
        <td data-testid="received-timestamp">{{ stream.latest?.receivedTimestamp }}</td>
        <td data-testid="delivery">
          {{ stream.row?.delivery }}
          <span v-if="stream.row?.origin">({{ stream.row.origin }})</span>
        </td>
      </tr>
    </tbody>
  </v-table>
</template>

<style scoped>
td,
th {
  white-space: nowrap;
}

td span.d-block {
  white-space: normal;
}
</style>
