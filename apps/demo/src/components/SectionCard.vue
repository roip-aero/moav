<script setup lang="ts">
import { useId } from 'vue';

/** The card every section of a workspace is laid out in: title, optional note and actions, content. */
defineProps<{ title: string; note?: string }>();
const id = useId();
</script>

<template>
  <v-card tag="section" class="section-card" :aria-labelledby="id">
    <div class="head">
      <h2 :id="id" class="title moav-display" tabindex="-1">{{ title }}</h2>
      <slot name="status" />
      <span v-if="note" class="moav-muted moav-caption">{{ note }}</span>
      <div v-if="$slots.actions" class="actions"><slot name="actions" /></div>
    </div>
    <div class="body"><slot /></div>
  </v-card>
</template>

<style scoped>
/* Lets a grid column be narrower than the tables in it. */
.section-card {
  min-width: 0;
}

.head {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: var(--moav-space-xs) var(--moav-space-sm);
  min-height: 3rem;
  padding: var(--moav-space-sm) var(--moav-space-md);
  border-bottom: 1px solid rgba(var(--v-border-color), var(--v-border-opacity));
  background: rgb(var(--v-theme-panel));
}

.title {
  margin: 0;
  font-size: var(--moav-text-title);
  font-weight: 600;
  line-height: 1.3;
}

.actions {
  display: flex;
  flex-wrap: wrap;
  gap: var(--moav-space-sm);
  margin-left: auto;
}

.body {
  padding: var(--moav-space-md);
}
</style>
