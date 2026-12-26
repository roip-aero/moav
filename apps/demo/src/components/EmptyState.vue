<script setup lang="ts">
/** Nothing to show yet; the message says what the user can do. Actions go in the default slot. */
defineProps<{ message: string; title?: string }>();
</script>

<template>
  <div class="empty-state">
    <!-- A trace waiting for data. -->
    <svg viewBox="0 0 64 24" width="64" height="24" aria-hidden="true">
      <path d="M2 16h10l5-9 7 12 5-7h8" />
      <path class="pending" d="M40 12h22" />
    </svg>
    <p v-if="title" class="moav-subheading title">{{ title }}</p>
    <p class="moav-muted">{{ message }}</p>
    <div v-if="$slots.default" class="actions"><slot /></div>
  </div>
</template>

<style scoped>
.empty-state {
  display: flex;
  flex-direction: column;
  align-items: center;
  padding: var(--moav-space-lg) var(--moav-space-md);
  border-radius: var(--moav-radius-control);
  background: rgb(var(--v-theme-panel));
  text-align: center;
}

svg {
  margin-bottom: var(--moav-space-sm);
}

path {
  fill: none;
  stroke: rgb(var(--v-theme-primary));
  stroke-width: 2;
  stroke-linecap: round;
  stroke-linejoin: round;
}

.pending {
  stroke: rgba(var(--v-theme-on-surface), 0.4);
  stroke-dasharray: 2 6;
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
