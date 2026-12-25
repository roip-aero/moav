<script setup lang="ts">
import type { Failure } from './model';

defineProps<{ failure: Failure }>();
const emit = defineEmits<{ retry: [] }>();
</script>

<template>
  <v-alert
    :type="failure.kind === 'disabled' || failure.kind === 'limit' ? 'warning' : 'error'"
    variant="tonal"
    :title="failure.title"
    :data-testid="`history-failure-${failure.kind}`"
  >
    <p>{{ failure.message }}</p>
    <v-btn variant="text" @click="emit('retry')">{{ failure.action }}</v-btn>
  </v-alert>
</template>
