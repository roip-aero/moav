<script setup lang="ts">
import { keyOf } from './model';
import { useOperationsStore } from './store';

const store = useOperationsStore();
</script>

<template>
  <div class="operations">
    <section v-for="group in store.groups" :key="group.providerId" data-testid="operation-source">
      <h3 class="moav-subheading">{{ group.title }}</h3>
      <ul class="moav-choices" :aria-label="`Operations of ${group.title}`">
        <li v-for="operation in group.operations" :key="keyOf(operation)">
          <button
            type="button"
            :aria-current="keyOf(operation) === store.selectedKey ? 'true' : undefined"
            data-testid="operation"
            :data-provider="operation.providerId"
            :data-operation="operation.id"
            @click="store.select(keyOf(operation))"
          >
            <span class="name">{{ operation.id }}</span>
            <span class="moav-muted moav-caption">{{ operation.description }}</span>
          </button>
        </li>
      </ul>
    </section>
  </div>
</template>

<style scoped>
.moav-subheading {
  position: sticky;
  top: 0;
  z-index: 1;
  margin: 0;
  padding: var(--moav-space-sm) 0;
  border-bottom: 1px solid rgba(var(--v-border-color), var(--v-border-opacity));
  background: rgb(var(--v-theme-surface));
}

@media (min-width: 1200px) {
  .operations {
    max-height: calc(100vh - 13rem);
    overflow: auto;
    /* Room for the focus ring of the rows. */
    margin: 0 calc(-1 * var(--moav-space-sm));
    padding: 0 var(--moav-space-sm);
  }
}

@media (max-width: 1199px) {
  .operations {
    max-height: 20rem;
    overflow: auto;
    margin: 0 calc(-1 * var(--moav-space-sm));
    padding: 0 var(--moav-space-sm);
  }
}
</style>
