<script setup lang="ts">
// Every select of the application. Vuetify gives the frame of a select the combobox role as well as its input, but
// forwards ARIA attributes to the input only, so the frame is named here, after it is rendered.
import { onMounted, onUpdated, useTemplateRef } from 'vue';
import type { ComponentPublicInstance } from 'vue';

/** Other attributes and listeners go to the v-select. */
const props = defineProps<{ label: string }>();
const select = useTemplateRef<ComponentPublicInstance>('select');

function nameFrame(): void {
  select.value?.$el.querySelector('.v-field[role="combobox"]')?.setAttribute('aria-label', props.label);
}

onMounted(nameFrame);
onUpdated(nameFrame);
</script>

<template>
  <v-select ref="select" :label="label" />
</template>
