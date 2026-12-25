<script setup lang="ts">
withDefaults(defineProps<{ message: string; retryLabel?: string }>(), { retryLabel: 'Retry' });
const emit = defineEmits<{ retry: [] }>();
</script>

<template>
  <v-alert type="error">
    {{ message }}
    <template #append>
      <v-btn variant="outlined" size="small" @click="emit('retry')">{{ retryLabel }}</v-btn>
    </template>
  </v-alert>
</template>
