<script setup lang="ts">
withDefaults(defineProps<{ message: string; retryLabel?: string }>(), { retryLabel: 'Retry' });
const emit = defineEmits<{ retry: [] }>();
</script>

<template>
  <v-alert type="error" variant="tonal">
    {{ message }}
    <template #append>
      <v-btn variant="text" @click="emit('retry')">{{ retryLabel }}</v-btn>
    </template>
  </v-alert>
</template>
