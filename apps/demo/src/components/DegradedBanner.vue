<script setup lang="ts">
/** Something works only partly; what is shown stays usable. */
defineProps<{ message: string }>();
</script>

<template>
  <v-alert type="warning" role="status">{{ message }}</v-alert>
</template>
