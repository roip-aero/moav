<script setup lang="ts">
import { computed } from 'vue';
import ScrollArea from '../../components/ScrollArea.vue';
import SectionCard from '../../components/SectionCard.vue';
import TimeStamp from '../../components/TimeStamp.vue';
import { formatCount, formatTimestamp } from '../../format';
import FailureState from './FailureState.vue';
import FlagList from './FlagList.vue';
import { valueText } from './model';
import { useHistoryStore } from './store';

const store = useHistoryStore();
const streams = computed(() => new Map(store.options.map((o) => [o.value, o])));
</script>

<template>
  <SectionCard title="Raw observations">
    <template #status>
      <span class="moav-muted moav-caption" data-testid="history-row-count">
        {{ formatCount(store.result?.rows.length ?? 0) }} observations shown
      </span>
    </template>
    <ScrollArea label="Raw observations" max-height="26rem">
      <table class="moav-table">
        <thead>
          <tr>
            <th scope="col">Stream</th>
            <th scope="col" class="number">Value</th>
            <th scope="col">Source time</th>
            <th scope="col">Receipt time</th>
            <th scope="col">Flags</th>
            <th scope="col">Report</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in store.result?.rows ?? []" :key="row.key" data-testid="history-row">
            <td class="stream" data-testid="history-row-stream">{{ streams.get(row.stream)?.title ?? row.stream }}</td>
            <td class="number">{{ valueText(row.observation, streams.get(row.stream)?.signal.unit) }}</td>
            <td data-testid="history-row-source-time">
              <TimeStamp :value="row.observation.sourceTimestamp" missing="not provided" />
            </td>
            <td data-testid="history-row-received-time"><TimeStamp :value="row.observation.receivedTimestamp" /></td>
            <td><FlagList :flags="row.observation.flags" :validity="row.observation.validity" /></td>
            <td>
              <v-btn
                size="x-small"
                :aria-label="`Open the original report of ${streams.get(row.stream)?.title ?? row.stream}, received ${formatTimestamp(row.observation.receivedTimestamp)}`"
                data-testid="history-open-parent"
                @click="store.openParent(row.observation.observationRef)"
              >
                Open
              </v-btn>
            </td>
          </tr>
        </tbody>
      </table>
    </ScrollArea>
    <FailureState
      v-if="store.moreFailure"
      :failure="store.moreFailure"
      class="mt-2"
      @retry="store.moreFailure.kind === 'cursor' ? store.run() : store.loadMore()"
    />
    <p v-if="store.result?.nextCursor && store.full" class="mt-3 moav-caption" data-testid="history-row-limit">
      The view holds no more rows. Narrow the interval, or export the selection to get everything.
    </p>
    <v-btn
      v-else-if="store.result?.nextCursor"
      class="mt-3"
      size="small"
      :loading="store.loadingMore"
      data-testid="history-load-more"
      @click="store.loadMore()"
    >
      Load more
    </v-btn>
  </SectionCard>
</template>

<style scoped>
.stream {
  min-width: 12rem;
}
</style>
