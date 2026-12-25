<script setup lang="ts">
import { computed } from 'vue';
import FailureState from './FailureState.vue';
import FlagList from './FlagList.vue';
import { valueText } from './model';
import { useHistoryStore } from './store';

const store = useHistoryStore();
const streams = computed(() => new Map(store.options.map((o) => [o.value, o])));
</script>

<template>
  <v-card>
    <v-card-title>Raw observations</v-card-title>
    <v-card-text>
      <p data-testid="history-row-count">{{ store.result?.rows.length ?? 0 }} observations shown</p>
      <v-table density="compact" fixed-header height="420">
        <thead>
          <tr>
            <th>Stream</th>
            <th>Value</th>
            <th>Source time</th>
            <th>Receipt time</th>
            <th>Flags</th>
            <th>Parent</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in store.result?.rows ?? []" :key="row.key" data-testid="history-row">
            <td data-testid="history-row-stream">{{ streams.get(row.stream)?.title ?? row.stream }}</td>
            <td>{{ valueText(row.observation, streams.get(row.stream)?.signal.unit) }}</td>
            <td data-testid="history-row-source-time">{{ row.observation.sourceTimestamp ?? 'not supplied' }}</td>
            <td data-testid="history-row-received-time">{{ row.observation.receivedTimestamp }}</td>
            <td><FlagList :flags="row.observation.flags" :validity="row.observation.validity" /></td>
            <td>
              <v-btn
                size="small"
                variant="text"
                data-testid="history-open-parent"
                @click="store.openParent(row.observation.observationRef)"
              >
                Open
              </v-btn>
            </td>
          </tr>
        </tbody>
      </v-table>
      <FailureState
        v-if="store.moreFailure"
        :failure="store.moreFailure"
        class="mt-2"
        @retry="store.moreFailure.kind === 'cursor' ? store.run() : store.loadMore()"
      />
      <p v-if="store.result?.nextCursor && store.full" class="mt-2" data-testid="history-row-limit">
        The view holds no more rows. Narrow the interval, or export the selection to get everything.
      </p>
      <v-btn
        v-else-if="store.result?.nextCursor"
        class="mt-2"
        variant="tonal"
        :loading="store.loadingMore"
        data-testid="history-load-more"
        @click="store.loadMore()"
      >
        Load more
      </v-btn>
    </v-card-text>
  </v-card>
</template>
