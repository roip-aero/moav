<script setup lang="ts">
import { keyOf } from './model';
import { useOperationsStore } from './store';

const store = useOperationsStore();
</script>

<template>
  <section v-for="group in store.groups" :key="group.providerId" data-testid="operation-source">
    <h3 class="text-subtitle-1 mt-2">{{ group.title }}</h3>
    <v-list density="compact" :aria-label="`Operations of ${group.title}`">
      <v-list-item
        v-for="operation in group.operations"
        :key="keyOf(operation)"
        :active="keyOf(operation) === store.selectedKey"
        :aria-current="keyOf(operation) === store.selectedKey ? 'true' : undefined"
        data-testid="operation"
        :data-provider="operation.providerId"
        :data-operation="operation.id"
        @click="store.select(keyOf(operation))"
      >
        <v-list-item-title class="text-wrap">
          {{ operation.id }} <span class="text-medium-emphasis">v{{ operation.version }}</span>
        </v-list-item-title>
        <div class="text-body-2">{{ operation.description }}</div>
        <dl class="moav-facts text-caption text-medium-emphasis">
          <dt>Capabilities</dt>
          <dd data-testid="capabilities">{{ operation.capabilities.join(', ') || 'none' }}</dd>
          <dt>Target</dt>
          <dd data-testid="target-policy">
            {{ operation.target.requirement
            }}{{ operation.target.entityTypes.length ? ` (${operation.target.entityTypes.join(', ')})` : '' }}
          </dd>
          <dt>Timeout</dt>
          <dd data-testid="timeout-bounds">
            {{ operation.timeout.minimumMs }}–{{ operation.timeout.maximumMs }} ms, default
            {{ operation.timeout.defaultMs }} ms
          </dd>
          <dt>Cancellable</dt>
          <dd data-testid="cancellable">{{ operation.cancellable ? 'yes' : 'no' }}</dd>
          <dt>Progress</dt>
          <dd data-testid="progress-support">{{ operation.supportsProgress ? 'yes' : 'no' }}</dd>
        </dl>
      </v-list-item>
    </v-list>
  </section>
</template>

<style scoped>
.moav-facts {
  display: grid;
  grid-template-columns: max-content minmax(0, 1fr);
  column-gap: var(--moav-space-sm);
  overflow-wrap: anywhere;
}
</style>
