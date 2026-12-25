<script setup lang="ts">
/** Nothing to show yet; the message says what the user can do. Actions go in the default slot. */
defineProps<{ message: string; title?: string }>();
</script>

<template>
  <div class="empty-state">
    <p v-if="title" class="moav-subheading title">{{ title }}</p>
    <p class="moav-muted">{{ message }}</p>
    <div v-if="$slots.default" class="actions"><slot /></div>
  </div>
</template>

<style scoped>
.empty-state {
  padding: var(--moav-space-md);
  border: 1px dashed rgba(var(--v-border-color), 0.32);
  border-radius: var(--moav-radius-control);
}

p {
  margin: 0;
  max-width: 64ch;
}

.title {
  margin-bottom: var(--moav-space-xs);
}

.actions {
  margin-top: var(--moav-space-sm);
}
</style>
