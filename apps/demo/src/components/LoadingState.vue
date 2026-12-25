<script setup lang="ts">
withDefaults(defineProps<{ message?: string }>(), { message: 'Loading…' });
</script>

<template>
  <div class="moav-state moav-muted d-flex align-center ga-3" role="status">
    <v-progress-circular indeterminate size="20" width="2" aria-hidden="true" />
    <span>{{ message }}</span>
  </div>
</template>

<style scoped>
.moav-state {
  padding: var(--moav-space-sm) 0;
}
</style>
