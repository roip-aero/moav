<script setup lang="ts">
/** Nothing to show yet; the message says what the user can do. Actions go in the default slot. */
defineProps<{ message: string; title?: string }>();
</script>

<template>
  <div class="moav-state text-medium-emphasis">
    <p v-if="title" class="text-subtitle-1">{{ title }}</p>
    <p>{{ message }}</p>
    <slot />
  </div>
</template>

<style scoped>
.moav-state {
  padding: var(--moav-space-sm) 0;
}
</style>
