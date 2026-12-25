<script setup lang="ts">
import { computed } from 'vue';
import ScrollArea from '../../components/ScrollArea.vue';
import SectionCard from '../../components/SectionCard.vue';
import TimeStamp from '../../components/TimeStamp.vue';
import { formatTimestamp } from '../../format';
import FlagList from './FlagList.vue';
import { valueText } from './model';
import { useHistoryStore } from './store';

const store = useHistoryStore();
const titles = computed(() => new Map(store.options.map((o) => [o.value, o.title])));
</script>

<template>
  <SectionCard title="State transitions">
    <ScrollArea label="State transitions" max-height="26rem">
      <table class="moav-table">
        <thead>
          <tr>
            <th scope="col">Time</th>
            <th scope="col">Stream</th>
            <th scope="col">Previous</th>
            <th scope="col">New value</th>
            <th scope="col">Flags</th>
            <th scope="col">Report</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in store.result?.transitions ?? []" :key="row.key" data-testid="history-transition">
            <td>
              <TimeStamp :value="row.timestamp" />
              <span v-if="row.usedReceiptFallback" class="moav-muted d-block">receipt time</span>
            </td>
            <td>{{ titles.get(row.stream) ?? row.stream }}</td>
            <td data-testid="history-transition-previous">
              {{ row.previous ? valueText(row.previous) : 'no earlier state known' }}
            </td>
            <td class="font-weight-bold" data-testid="history-transition-value">{{ valueText(row.observation) }}</td>
            <td><FlagList :flags="row.observation.flags" :validity="row.observation.validity" /></td>
            <td>
              <v-btn
                size="x-small"
                :aria-label="`Open the original report of ${titles.get(row.stream) ?? row.stream}, at ${formatTimestamp(row.timestamp)}`"
                @click="store.openParent(row.observation.observationRef)"
              >
                Open
              </v-btn>
            </td>
          </tr>
        </tbody>
      </table>
    </ScrollArea>
  </SectionCard>
</template>
