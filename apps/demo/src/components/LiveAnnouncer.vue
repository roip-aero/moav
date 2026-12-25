<script setup lang="ts">
/**
 * Tells screen readers about a change of state. The region is always present, so a new message is announced; pass text
 * that changes with states only, never with samples or progress.
 */
defineProps<{ message: string }>();
</script>

<template>
  <p class="d-sr-only" role="status" aria-live="polite" data-testid="announcer">{{ message }}</p>
</template>
