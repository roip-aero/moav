<script setup lang="ts">
import { computed } from 'vue';
import { STATUS_LOOKS } from './model';
import type { ShownStatus } from './model';

const props = defineProps<{ status: ShownStatus }>();
const look = computed(() => STATUS_LOOKS[props.status]);
</script>

<template>
  <v-chip :color="look.tone" :variant="look.variant" size="small" data-testid="status" :data-status="status">
    <span aria-hidden="true" class="mr-1">{{ look.glyph }}</span>
    {{ look.label }}
  </v-chip>
</template>
