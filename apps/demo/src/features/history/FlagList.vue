<script setup lang="ts">
import type { SignalObservation } from '@moav/client';
import { FLAG_LABELS } from './model';

defineProps<{ flags: SignalObservation['flags']; validity?: SignalObservation['validity'] }>();
</script>

<template>
  <span class="d-inline-flex flex-wrap ga-1">
    <v-chip v-for="flag in flags" :key="flag" size="x-small" variant="outlined">{{ FLAG_LABELS[flag] }}</v-chip>
    <v-chip v-if="validity === 'invalid'" size="x-small" variant="outlined">Invalid</v-chip>
    <span v-if="!flags.length && validity !== 'invalid'" class="text-medium-emphasis">none</span>
  </span>
</template>
