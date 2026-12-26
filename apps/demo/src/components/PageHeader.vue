<script setup lang="ts">
/** The one heading of a workspace, what it is for, and its page-wide actions. */
defineProps<{ title: string; description: string }>();
</script>

<template>
  <header class="page-header">
    <div class="about">
      <h1 class="moav-display">{{ title }}</h1>
      <p class="moav-muted">{{ description }}</p>
    </div>
    <div v-if="$slots.actions" class="actions"><slot name="actions" /></div>
  </header>
</template>

<style scoped>
.page-header {
  display: flex;
  flex-wrap: wrap;
  align-items: flex-end;
  justify-content: space-between;
  gap: var(--moav-space-sm) var(--moav-space-lg);
  margin-bottom: var(--moav-space-lg);
}

.about {
  min-width: 0;
}

h1 {
  margin: 0;
  font-size: var(--moav-text-heading);
  font-weight: 700;
  line-height: 1.15;
  letter-spacing: 0.01em;
}

p {
  margin: 0;
  max-width: 110ch;
}

.actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: var(--moav-space-sm);
}
</style>
