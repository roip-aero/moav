<script setup lang="ts">
withDefaults(defineProps<{ message?: string }>(), { message: 'Loading…' });
</script>

<template>
  <div class="moav-state" role="status">
    <div class="d-flex align-center ga-3 moav-muted">
      <v-progress-circular indeterminate color="primary" size="20" width="2" aria-hidden="true" />
      <span>{{ message }}</span>
    </div>
    <div class="skeleton" aria-hidden="true"><i /><i /><i /></div>
  </div>
</template>

<style scoped>
.moav-state {
  padding: var(--moav-space-sm) 0;
}

.skeleton i {
  display: block;
  height: 0.625rem;
  margin-top: 0.75rem;
  border-radius: var(--moav-radius-control);
  background: rgba(var(--v-theme-on-surface), 0.09);
  animation: breathe 1.6s ease-in-out infinite;
}

.skeleton i:nth-child(2) {
  width: 78%;
}

.skeleton i:nth-child(3) {
  width: 54%;
}

@keyframes breathe {
  50% {
    opacity: 0.45;
  }
}
</style>
