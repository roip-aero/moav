<script setup lang="ts">
/** Scrolls wide or long content inside itself; focusable, so the keyboard can scroll it too. */
defineProps<{ label: string; maxHeight?: string }>();
</script>

<template>
  <div class="scroll-area" role="region" tabindex="0" :aria-label="label" :style="{ maxHeight }">
    <slot />
  </div>
</template>

<style scoped>
.scroll-area {
  position: relative;
  max-width: 100%;
  overflow: auto;
}
</style>
