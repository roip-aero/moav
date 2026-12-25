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
  <v-text-field
    v-model="query"
    label="Search sources, entities, reports and signals"
    density="compact"
    hide-details
    clearable
    class="mb-2"
    data-testid="tree-search"
  />
  <EmptyState v-if="!visible.length" message="Nothing matches the search." data-testid="tree-no-match" />
  <ul v-else class="tree" data-testid="discovery-tree">
    <DiscoveryNode v-for="node in visible" :key="node.id" :node="node" />
  </ul>
</template>

<style scoped>
.tree {
  max-height: 24rem;
  overflow: auto;
}
</style>
