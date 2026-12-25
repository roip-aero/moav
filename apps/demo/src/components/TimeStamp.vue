<script setup lang="ts">
import { computed } from 'vue';
import { formatLocalTime, formatTimestamp } from '../format';

/** A time in UTC, to the millisecond. The exact text and the local time are in the tooltip. */
const props = defineProps<{ value: string | null | undefined; timeOnly?: boolean; missing?: string }>();

const shown = computed(() => (props.value ? formatTimestamp(props.value, props.timeOnly) : ''));
const title = computed(() => (props.value ? `${props.value} (local time ${formatLocalTime(props.value)})` : undefined));
</script>

<template>
  <time v-if="value" class="time-stamp" :datetime="value" :title="title">{{ shown }}</time>
  <span v-else class="moav-muted">{{ missing ?? 'none' }}</span>
</template>

<style scoped>
.time-stamp {
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
}
</style>
