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
        <span class="moav-muted kind">{{ node.detail }}</span>
      </label>
      <span v-else class="leaf plain">
        <span>{{ node.label }}</span>
        <span class="moav-muted kind">{{ node.detail }}, not plottable</span>
      </span>
    </template>
    <template v-else>
      <details open>
        <summary :class="node.type">
          <span class="name">{{ node.label }}</span>
          <span class="moav-muted kind">{{ node.type }}</span>
          <span v-if="node.detail" class="moav-muted kind">{{ node.detail }}</span>
        </summary>
        <v-btn
          v-if="node.report"
          size="x-small"
          class="toggle"
          :aria-label="`${reportSelected ? 'Remove report' : 'Subscribe report'} ${node.label}`"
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
        <p v-else class="moav-muted ml-4">Nothing declared.</p>
      </details>
    </template>
  </li>
</template>

<style scoped>
li {
  list-style: none;
}

ul {
  margin-left: 5px;
  padding-left: 0.75rem;
  border-left: 1px solid rgba(var(--v-border-color), var(--v-border-opacity));
}

summary {
  padding: 2px 0;
}

.name {
  font-weight: 600;
}

.category .name {
  font-weight: 400;
}

.source .name {
  font-family: var(--moav-font-display);
  font-size: var(--moav-text-body);
}

.kind {
  margin-left: var(--moav-space-sm);
}

.toggle {
  margin: 2px 0 var(--moav-space-xs) 1.125rem;
}

.leaf {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  min-height: 1.75rem;
}

.leaf input {
  width: 1rem;
  height: 1rem;
  margin: 0 var(--moav-space-sm) 0 0;
  accent-color: rgb(var(--v-theme-primary));
}

label.leaf {
  padding-inline: var(--moav-space-xs);
  border-radius: var(--moav-radius-control);
  cursor: pointer;
}

label.leaf:hover {
  background: rgba(var(--v-theme-on-surface), 0.05);
}

label.leaf:has(input:checked) {
  background: rgba(var(--v-theme-primary), 0.1);
  font-weight: 600;
}

/* Lines up with the names that have a checkbox. */
.plain {
  padding-left: 1.5rem;
}
</style>
