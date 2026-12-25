<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import type { Option } from '../../catalog';
import { defaultValues } from './model';
import { useSourcesStore } from './store';
import type { Control } from './store';

/** One operation of one source. The inputs and their names come from its input schema. */
const props = defineProps<{ providerId: string; sourceName: string; control: Control; entities: readonly Option[] }>();
const store = useSourcesStore();

const values = ref<Record<string, string | boolean>>({});
const entityId = ref('');
const targeted = computed(() => props.control.operation.target.requirement !== 'none');
const action = computed(() => props.control.kind.charAt(0).toUpperCase() + props.control.kind.slice(1));

watch(
  () => props.control.fields,
  (fields) => {
    values.value = defaultValues(fields ?? []);
  },
  { immediate: true },
);

function submit(): void {
  void store.run(props.providerId, props.control, values.value, entityId.value || undefined);
}
</script>

<template>
  <form class="moav-control" data-testid="control" :data-kind="control.kind" @submit.prevent="submit">
    <template v-if="control.fields">
      <label v-for="field in control.fields" :key="field.name" class="moav-field">
        <span>{{ field.name }}</span>
        <select v-if="field.choices" v-model="values[field.name]" :data-field="field.name">
          <option value="" disabled>Choose…</option>
          <option v-for="choice in field.choices" :key="choice" :value="choice">{{ choice }}</option>
        </select>
        <input v-else-if="field.kind === 'boolean'" v-model="values[field.name]" type="checkbox" />
        <input
          v-else
          v-model="values[field.name]"
          type="text"
          :inputmode="field.kind === 'string' ? 'text' : 'decimal'"
          :data-field="field.name"
          size="6"
        />
      </label>
      <label v-if="targeted" class="moav-field">
        <span>Target</span>
        <select v-model="entityId">
          <option value="">None</option>
          <option v-for="entity in entities" :key="entity.value" :value="entity.value">{{ entity.title }}</option>
        </select>
      </label>
      <v-btn type="submit" size="small" variant="tonal" :loading="control.pending" :disabled="control.pending">
        {{ action }} {{ sourceName }}
      </v-btn>
    </template>
    <span v-else-if="control.schemaError" class="text-error">
      {{ action }}: input description unavailable ({{ control.schemaError }})
      <v-btn size="small" variant="text" @click="store.loadSchemas()">Retry</v-btn>
    </span>
    <span v-else-if="control.fields === null" class="text-medium-emphasis">
      {{ action }}: this input cannot be edited here.
    </span>
    <span v-else class="text-medium-emphasis">{{ action }}: loading…</span>
  </form>
</template>

<style scoped>
.moav-control {
  display: flex;
  flex-wrap: wrap;
  gap: var(--moav-space-sm);
  align-items: center;
}

.moav-field {
  display: inline-flex;
  gap: var(--moav-space-xs);
  align-items: center;
  font-size: var(--moav-text-caption);
}

.moav-field select,
.moav-field input {
  border: 1px solid rgba(var(--v-border-color), var(--v-border-opacity));
  border-radius: 4px;
  padding: var(--moav-space-xs);
  background: rgb(var(--v-theme-surface));
  color: inherit;
  max-width: 14rem;
}
</style>
