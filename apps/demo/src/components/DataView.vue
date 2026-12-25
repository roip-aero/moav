<script setup lang="ts">
import { computed } from 'vue';
import { MAX_DATA_ROWS, dataRows } from '../data';
import { exactJson } from '../format';

/** A JSON value as fields, with its exact JSON text one click away. */
const props = defineProps<{ value: unknown; label: string; testid?: string }>();
const rows = computed(() => dataRows(props.value));
</script>

<template>
  <div class="data-view">
    <dl class="moav-facts" :aria-label="label">
      <template v-for="row in rows" :key="row.key">
        <dt :style="{ '--depth': row.depth }" :class="{ group: row.text === null }">{{ row.label }}</dt>
        <dd>{{ row.text ?? '' }}</dd>
      </template>
    </dl>
    <p v-if="rows.length >= MAX_DATA_ROWS" class="moav-muted moav-caption">
      Only the first {{ MAX_DATA_ROWS }} fields are listed. The JSON is complete.
    </p>
    <details>
      <summary class="moav-caption moav-muted">Show JSON</summary>
      <pre tabindex="0" :aria-label="`${label} as JSON`" :data-testid="testid">{{ exactJson(value) }}</pre>
    </details>
  </div>
</template>

<style scoped>
.moav-facts dt {
  padding-left: calc(var(--depth) * var(--moav-space-md));
}

.moav-facts dd {
  font-variant-numeric: tabular-nums;
}

.group {
  font-weight: 600;
}

details {
  margin-top: var(--moav-space-xs);
}

pre {
  max-height: 16rem;
  overflow: auto;
  padding: var(--moav-space-sm);
  border-radius: var(--moav-radius-control);
  background: rgba(var(--v-theme-on-surface), 0.05);
}
</style>
