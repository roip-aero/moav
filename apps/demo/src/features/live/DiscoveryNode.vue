<script setup lang="ts">
import { computed } from 'vue';
import { reportSelectionId, signalSelectionId } from './selection';
import { useMoavStore } from './store';
import type { TreeNode } from './tree';

const props = defineProps<{ node: TreeNode }>();
const store = useMoavStore();

const signalId = computed(() => (props.node.stream ? signalSelectionId(props.node.stream) : null));
const reportId = computed(() => (props.node.report ? reportSelectionId(props.node.report) : null));
const signalSelected = computed(() => signalId.value !== null && store.selectedIds.has(signalId.value));
const reportSelected = computed(() => reportId.value !== null && store.selectedIds.has(reportId.value));

function toggleSignal(box: { checked: boolean }): void {
  if (!props.node.stream || !signalId.value) return;
  if (signalSelected.value) {
    store.remove(signalId.value);
  } else {
    store.addSignal(props.node.stream);
  }
  // A refused selection must not leave the box ticked.
  box.checked = signalSelected.value;
}

function toggleReport(): void {
  if (!props.node.report || !reportId.value) return;
  if (reportSelected.value) {
    store.remove(reportId.value);
  } else {
    store.addReport(props.node.report);
  }
}
</script>

<template>
  <li :data-node-type="node.type" :data-testid="`tree-${node.type}`">
    <template v-if="node.type === 'signal'">
      <label v-if="node.stream" class="leaf">
        <input
          type="checkbox"
          :checked="signalSelected"
          :data-provider="node.stream.providerId"
          :data-entity="node.stream.entityId ?? ''"
          :data-signal="node.stream.signalId"
          @change="toggleSignal($event.target as unknown as { checked: boolean })"
        />
        <span>{{ node.label }}</span>
        <span class="text-medium-emphasis">{{ node.detail }}</span>
      </label>
      <span v-else class="leaf">
        <span>{{ node.label }}</span>
        <span class="text-medium-emphasis">{{ node.detail }}, not plottable</span>
      </span>
    </template>
    <template v-else>
      <details open>
        <summary>
          <span :class="{ 'font-weight-medium': node.type !== 'category' }">{{ node.label }}</span>
          <span class="text-medium-emphasis ml-2">{{ node.type }}</span>
          <span v-if="node.detail" class="text-medium-emphasis ml-2">{{ node.detail }}</span>
        </summary>
        <v-btn
          v-if="node.report"
          size="x-small"
          variant="outlined"
          class="ml-4 my-1"
          :aria-pressed="reportSelected"
          :data-provider="node.report.providerId"
          :data-entity="node.report.entityId ?? ''"
          :data-report="node.report.reportId"
          data-testid="report-toggle"
          @click="toggleReport"
        >
          {{ reportSelected ? 'Remove report' : 'Subscribe report' }}
        </v-btn>
        <ul v-if="node.children.length">
          <DiscoveryNode v-for="child in node.children" :key="child.id" :node="child" />
        </ul>
        <p v-else class="text-medium-emphasis ml-4">Nothing declared.</p>
      </details>
    </template>
  </li>
</template>

<style scoped>
li {
  list-style: none;
}

ul {
  padding-left: var(--moav-space-md);
}

summary {
  cursor: pointer;
}

.leaf {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: var(--moav-space-sm);
  padding: var(--moav-space-xs) 0;
}
</style>
