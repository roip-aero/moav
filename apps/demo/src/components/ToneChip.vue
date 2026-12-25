<script setup lang="ts">
import type { StatusTone } from '../tokens';

/** A state in words; the colour only repeats it. */
defineProps<{ tone: StatusTone }>();
</script>

<template>
  <v-chip :color="tone" size="small" variant="tonal"><slot /></v-chip>
</template>
