<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import type { Option } from '../../catalog';
import { CONTROL_LABELS, defaultValues } from './model';
import { useSourcesStore } from './store';
import type { Control } from './store';

/** One operation of one source. The inputs and their names come from its input schema. */
const props = defineProps<{ providerId: string; sourceName: string; control: Control; entities: readonly Option[] }>();
const store = useSourcesStore();

const values = ref<Record<string, string | boolean>>({});
const entityId = ref('');
const targeted = computed(() => props.control.operation.target.requirement !== 'none');
const action = computed(() => CONTROL_LABELS[props.control.kind]);
const plain = computed(() => props.control.fields?.length === 0 && !targeted.value);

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
  <form
    class="control"
    :class="{ plain }"
    data-testid="control"
    :data-kind="control.kind"
    novalidate
    @submit.prevent="submit"
  >
    <template v-if="control.fields">
      <label
        v-for="field in control.fields"
        :key="field.name"
        class="field"
        :class="{ check: field.kind === 'boolean' }"
      >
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
      <label v-if="targeted" class="field">
        <span>Target</span>
        <select v-model="entityId">
          <option value="">None</option>
          <option v-for="entity in entities" :key="entity.value" :value="entity.value">{{ entity.title }}</option>
        </select>
      </label>
      <v-btn
        type="submit"
        size="small"
        :aria-label="`${action}: ${sourceName}`"
        :loading="control.pending"
        :disabled="control.pending"
      >
        {{ action }}
      </v-btn>
    </template>
    <span v-else-if="control.schemaError" class="moav-caption">
      {{ action }}: input description unavailable ({{ control.schemaError }})
      <v-btn size="small" variant="text" @click="store.loadSchemas()">Retry</v-btn>
    </span>
    <span v-else-if="control.fields === null" class="moav-muted moav-caption">
      {{ action }}: this input cannot be edited here.
    </span>
    <span v-else class="moav-muted moav-caption">{{ action }}: loading…</span>
  </form>
</template>

<style scoped>
.control {
  display: flex;
  flex: 1 1 100%;
  flex-wrap: wrap;
  gap: var(--moav-space-sm);
  align-items: end;
}

/* Controls without inputs share a line. */
.control.plain {
  flex: 0 0 auto;
}

.field {
  display: grid;
  gap: 2px;
  font-size: var(--moav-text-caption);
}

.field.check {
  display: flex;
  gap: var(--moav-space-xs);
  align-items: center;
  min-height: 28px;
}

.field :is(select, input:not([type='checkbox'])) {
  min-height: 28px;
  max-width: 11rem;
  padding: 0 var(--moav-space-sm);
  border: 1px solid rgba(var(--v-theme-on-surface), 0.5);
  border-radius: var(--moav-radius-control);
  background: rgb(var(--v-theme-surface));
  color: inherit;
}

.field option {
  background: rgb(var(--v-theme-surface));
  color: rgb(var(--v-theme-on-surface));
}
</style>
