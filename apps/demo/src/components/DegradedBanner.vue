<script setup lang="ts">
/** Something works only partly; what is shown stays usable. */
defineProps<{ message: string }>();
</script>

<template>
  <v-alert type="warning" variant="tonal" role="status">{{ message }}</v-alert>
</template>
