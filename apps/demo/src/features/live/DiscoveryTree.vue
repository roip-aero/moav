<script setup lang="ts">
import type { CatalogManifest } from '@moav/client';
import { computed, ref } from 'vue';
import EmptyState from '../../components/EmptyState.vue';
import DiscoveryNode from './DiscoveryNode.vue';
import { buildTree, filterTree } from './tree';

const props = defineProps<{ catalog: CatalogManifest }>();

const query = ref<string | null>('');
const tree = computed(() => buildTree(props.catalog));
const visible = computed(() => filterTree(tree.value, query.value ?? ''));
</script>

<template>
  <v-text-field v-model="query" label="Search the catalog" clearable class="mb-3" data-testid="tree-search" />
  <EmptyState
    v-if="!visible.length"
    title="No match"
    message="Search by the name, identifier or tag of a source, entity, report or signal."
    data-testid="tree-no-match"
  >
    <v-btn size="small" @click="query = ''">Clear search</v-btn>
  </EmptyState>
  <ul v-else class="tree" data-testid="discovery-tree">
    <DiscoveryNode v-for="node in visible" :key="node.id" :node="node" />
  </ul>
</template>

<style scoped>
.tree {
  max-height: 22rem;
  margin: 0 calc(-1 * var(--moav-space-sm)) 0 0;
  padding: 0 var(--moav-space-sm) 0 var(--moav-space-xs);
  overflow: auto;
  font-size: var(--moav-text-caption);
}

@media (min-width: 1200px) {
  .tree {
    max-height: max(22rem, calc(100vh - 19rem));
  }
}
</style>
