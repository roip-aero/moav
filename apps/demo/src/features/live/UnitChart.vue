<script setup lang="ts">
import { computed, ref } from 'vue';
import { nearest } from './chart';
import type { Vertex } from './chart';
import type { Chart } from './store';

const props = defineProps<{ chart: Chart; from: number; to: number }>();

const WIDTH = 600;
const HEIGHT = 160;
const PAD = 4;
/** Colour follows the stream; past eight colours the dash pattern tells them apart. */
const COLOURS = 8;
const DASHES = ['', '8 4', '2 4'];

const span = computed(() => Math.max(props.to - props.from, 1));
const x = (at: number): number => ((at - props.from) / span.value) * WIDTH;
const y = (value: number): number =>
  HEIGHT - PAD - ((value - props.chart.min) / (props.chart.max - props.chart.min)) * (HEIGHT - 2 * PAD);

const colour = (slot: number): string => `var(--series-${(slot % COLOURS) + 1})`;
const dash = (slot: number): string => DASHES[Math.floor(slot / COLOURS) % DASHES.length] ?? '';

function path(line: readonly Vertex[]): string {
  const points = line.map((v) => `${x(v.at).toFixed(1)},${y(v.y).toFixed(1)}`);
  // A lone point is a zero-length line, drawn as a dot by the round cap.
  return `M${points.join('L')}${points.length === 1 ? 'h0' : ''}`;
}

const hover = ref<number | null>(null);

function onMove(clientX: number, plot: unknown): void {
  const box = (plot as { getBoundingClientRect(): { left: number; width: number } }).getBoundingClientRect();
  hover.value = props.from + ((clientX - box.left) / box.width) * span.value;
}

const readout = computed(() => {
  const at = hover.value;
  if (at === null) return [];
  return props.chart.series.map((series) => ({
    id: series.id,
    label: series.label,
    value: nearest(series.lines, at, span.value / 50)?.y,
  }));
});

const time = (at: number): string => new Date(at).toLocaleTimeString();
</script>

<template>
  <figure class="live-chart" data-testid="unit-chart" :data-unit="chart.unit ?? ''">
    <figcaption class="text-subtitle-2">{{ chart.title }}</figcaption>
    <div class="scale">
      <span>{{ chart.max }}</span>
      <span>{{ chart.min }}</span>
    </div>
    <svg
      :viewBox="`0 0 ${WIDTH} ${HEIGHT}`"
      preserveAspectRatio="none"
      role="img"
      :aria-label="`${chart.title} over receipt time. The table below lists the current values.`"
      @pointermove="onMove($event.clientX, $event.currentTarget)"
      @pointerleave="hover = null"
    >
      <line class="grid" x1="0" :x2="WIDTH" :y1="PAD" :y2="PAD" />
      <line class="grid" x1="0" :x2="WIDTH" :y1="HEIGHT - PAD" :y2="HEIGHT - PAD" />
      <line v-if="hover !== null" class="crosshair" :x1="x(hover)" :x2="x(hover)" y1="0" :y2="HEIGHT" />
      <g v-for="series in chart.series" :key="series.id" data-testid="chart-series">
        <path
          v-for="(line, index) in series.lines"
          :key="index"
          class="series"
          :d="path(line)"
          :style="{ stroke: colour(series.slot), strokeDasharray: dash(series.slot) }"
        >
          <title>{{ series.label }}</title>
        </path>
      </g>
    </svg>
    <div class="times">
      <span>{{ time(from) }}</span>
      <span>receipt time</span>
      <span>{{ time(to) }}</span>
    </div>
    <ul class="legend">
      <li v-for="series in chart.series" :key="series.id">
        <svg width="24" height="8" aria-hidden="true">
          <line
            class="series"
            x1="2"
            x2="22"
            y1="4"
            y2="4"
            :style="{ stroke: colour(series.slot), strokeDasharray: dash(series.slot) }"
          />
        </svg>
        {{ series.label }}
      </li>
    </ul>
    <p v-if="hover !== null" class="text-caption" data-testid="chart-readout">
      {{ time(hover) }}:
      <span v-for="entry in readout" :key="entry.id" class="mr-3">{{ entry.label }} {{ entry.value ?? '—' }}</span>
    </p>
  </figure>
</template>

<style>
.live-chart {
  --series-1: #257de0;
  --series-2: #f47230;
  --series-3: #00b894;
  --series-4: #f2a600;
  --series-5: #ee7fac;
  --series-6: #008a17;
  --series-7: #6a4ce2;
  --series-8: #ec4647;
}

.v-theme--dark .live-chart {
  --series-1: #338ced;
  --series-2: #e76624;
  --series-3: #00a888;
  --series-4: #d28e05;
  --series-5: #e24d8b;
  --series-6: #0aac23;
  --series-7: #9887ef;
  --series-8: #eb6263;
}
</style>

<style scoped>
figure {
  margin: 0 0 var(--moav-space-lg);
}

figure > svg {
  display: block;
  width: 100%;
  height: 10rem;
}

.scale {
  display: flex;
  flex-direction: row-reverse;
  justify-content: space-between;
  gap: var(--moav-space-md);
  font-size: var(--moav-text-caption);
  font-variant-numeric: tabular-nums;
}

.scale span:first-child::before {
  content: 'max ';
}

.scale span:last-child::before {
  content: 'min ';
}

.times {
  display: flex;
  justify-content: space-between;
  font-size: var(--moav-text-caption);
}

.series {
  fill: none;
  stroke-width: 2;
  stroke-linecap: round;
  stroke-linejoin: round;
  vector-effect: non-scaling-stroke;
}

.grid,
.crosshair {
  stroke: currentcolor;
  stroke-opacity: 0.15;
  vector-effect: non-scaling-stroke;
}

.crosshair {
  stroke-opacity: 0.5;
}

.legend {
  display: flex;
  flex-wrap: wrap;
  gap: var(--moav-space-sm) var(--moav-space-md);
  list-style: none;
  font-size: var(--moav-text-caption);
}
</style>
