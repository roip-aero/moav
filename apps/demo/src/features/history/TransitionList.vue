<script setup lang="ts">
import { computed } from 'vue';
import FlagList from './FlagList.vue';
import { valueText } from './model';
import { useHistoryStore } from './store';

const store = useHistoryStore();
const titles = computed(() => new Map(store.options.map((o) => [o.value, o.title])));
</script>

<template>
  <v-card>
    <v-card-title>State transitions</v-card-title>
    <v-card-text>
      <v-table density="compact">
        <thead>
          <tr>
            <th>Time</th>
            <th>Stream</th>
            <th>Previous</th>
            <th>New value</th>
            <th>Flags</th>
            <th>Parent</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in store.result?.transitions ?? []" :key="row.key" data-testid="history-transition">
            <td>{{ row.timestamp }}{{ row.usedReceiptFallback ? ' (receipt time)' : '' }}</td>
            <td>{{ titles.get(row.stream) ?? row.stream }}</td>
            <td data-testid="history-transition-previous">
              {{ row.previous ? valueText(row.previous) : 'no earlier state known' }}
            </td>
            <td data-testid="history-transition-value">{{ valueText(row.observation) }}</td>
            <td><FlagList :flags="row.observation.flags" :validity="row.observation.validity" /></td>
            <td>
              <v-btn size="small" variant="text" @click="store.openParent(row.observation.observationRef)">Open</v-btn>
            </td>
          </tr>
        </tbody>
      </v-table>
    </v-card-text>
  </v-card>
</template>
