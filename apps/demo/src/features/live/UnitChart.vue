<script setup lang="ts">
// The legend is the readout: each stream's colour, name and current value, or its value under the pointer.
import { computed, ref } from 'vue';
import { formatAxis, formatClock, formatCount, formatValue } from '../../format';
import { seriesColors } from '../../tokens';
import { nearest, stepTime } from './chart';
import type { Vertex } from './chart';
import { useMoavStore } from './store';
import type { Chart } from './store';

const props = defineProps<{ chart: Chart; from: number; to: number }>();
const store = useMoavStore();

const WIDTH = 600;
const HEIGHT = 220;
const PAD = 4;
/**
 * Colour follows the stream. The dash pattern tells streams apart as well: only the first three are solid, the colours
 * that stay apart from each other for every kind of colour vision, and no two streams share both colour and dash.
 */
const COLOURS = seriesColors.light.length;
const DASHES = ['', '9 4', '2 4', '12 4 2 4', '6 3', '1 3', '16 5'];

const span = computed(() => Math.max(props.to - props.from, 1));
const x = (at: number): number => ((at - props.from) / span.value) * WIDTH;
const y = (value: number): number =>
  HEIGHT - PAD - ((value - props.chart.min) / (props.chart.max - props.chart.min)) * (HEIGHT - 2 * PAD);
const ticks = computed(() =>
  [4, 3, 2, 1, 0].map((quarter) => props.chart.min + ((props.chart.max - props.chart.min) * quarter) / 4),
);

const colour = (slot: number): string => `rgb(var(--v-theme-series-${(slot % COLOURS) + 1}))`;
const dash = (slot: number): string => DASHES[Math.floor(slot / 3) % DASHES.length] ?? '';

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

/** The keyboard way to what the pointer shows: arrows, Home and End move the cursor, Escape removes it. */
function onKey(event: { key: string; preventDefault(): void }): void {
  if (event.key === 'Escape') {
    hover.value = null;
    return;
  }
  const lines = props.chart.series.flatMap((series) => series.lines);
  const at = stepTime(lines, hover.value, event.key);
  if (at === undefined) return;
  event.preventDefault();
  hover.value = at;
}

const readout = computed(() =>
  props.chart.series.map((series) => {
    const latest = store.data.signals.get(series.id)?.latest;
    const at = hover.value;
    const value =
      at === null
        ? latest && formatValue(latest, undefined)
        : nearest(series.lines, at, span.value / 50)?.y.toLocaleString('en', { maximumFractionDigits: 6 });
    const { id, slot, name, origin, skipped } = series;
    return { id, slot, name, origin, skipped, value: value ?? '–' };
  }),
);

/** What a screen reader says for the cursor. Without one it stays the same, so arriving samples are not announced. */
const spoken = computed(() => {
  if (hover.value === null) return 'Newest values. Press an arrow key to read the values over time.';
  const values = readout.value.map((entry) => `${entry.name}, ${entry.origin}: ${entry.value}`).join('; ');
  return `Values at ${formatClock(hover.value)}. ${values}`;
});
</script>

<template>
  <figure class="live-chart" data-testid="unit-chart" :data-unit="chart.unit ?? ''">
    <figcaption>
      <span class="moav-subheading">{{ chart.title }}</span>
      <span class="moav-muted moav-caption" data-testid="chart-readout">
        {{ hover === null ? 'Current values' : `Values at ${formatClock(hover)}` }}
      </span>
    </figcaption>
    <div class="scale moav-muted" aria-hidden="true">
      <!-- Every other gridline is labelled; the hidden labels keep the others in step. -->
      <span v-for="(tick, index) in ticks" :key="index" :class="{ unlabelled: index % 2 }">{{ formatAxis(tick) }}</span>
    </div>
    <svg
      class="plot"
      :viewBox="`0 0 ${WIDTH} ${HEIGHT}`"
      preserveAspectRatio="none"
      role="slider"
      tabindex="0"
      :aria-label="`${chart.title} over receipt time, from ${formatAxis(chart.min)} to ${formatAxis(chart.max)}. Arrow keys read earlier values.`"
      :aria-valuemin="from"
      :aria-valuemax="to"
      :aria-valuenow="Math.round(hover ?? from)"
      :aria-valuetext="spoken"
      @pointermove="onMove($event.clientX, $event.currentTarget)"
      @pointerleave="hover = null"
      @keydown="onKey"
      @blur="hover = null"
    >
      <line v-for="(tick, index) in ticks" :key="index" class="grid" x1="0" :x2="WIDTH" :y1="y(tick)" :y2="y(tick)" />
      <line
        v-for="quarter in [1, 2, 3]"
        :key="`time-${quarter}`"
        class="grid time"
        :x1="(WIDTH * quarter) / 4"
        :x2="(WIDTH * quarter) / 4"
        y1="0"
        :y2="HEIGHT"
      />
      <line v-if="hover !== null" class="crosshair" :x1="x(hover)" :x2="x(hover)" y1="0" :y2="HEIGHT" />
      <g v-for="series in chart.series" :key="series.id" data-testid="chart-series">
        <path
          v-for="(line, index) in series.lines"
          :key="index"
          class="series"
          :d="path(line)"
          :style="{ stroke: colour(series.slot), strokeDasharray: dash(series.slot) }"
        />
      </g>
    </svg>
    <div class="times moav-muted">
      <span>{{ formatClock(from) }}</span>
      <span>receipt time</span>
      <span>{{ formatClock(to) }}</span>
    </div>
    <ul class="readout">
      <li v-for="entry in readout" :key="entry.id">
        <svg width="20" height="6" aria-hidden="true">
          <line
            class="series key"
            x1="2"
            x2="18"
            y1="3"
            y2="3"
            :style="{ stroke: colour(entry.slot), strokeDasharray: dash(entry.slot) }"
          />
        </svg>
        <span class="who">
          <span class="name">{{ entry.name }}</span>
          <span class="moav-muted">{{ entry.origin }}</span>
          <span v-if="entry.skipped" class="moav-muted" data-testid="chart-skipped">
            {{ formatCount(entry.skipped) }} late or duplicate observations not drawn; see History
          </span>
        </span>
        <span class="value moav-display">{{ entry.value }}</span>
      </li>
    </ul>
  </figure>
</template>

<style scoped>
.live-chart {
  display: grid;
  grid-template-areas:
    'caption caption'
    'scale plot'
    '. times'
    'readout readout';
  grid-template-columns: minmax(2.5rem, max-content) minmax(0, 1fr);
  column-gap: var(--moav-space-sm);
  margin: 0 0 var(--moav-space-lg);
  font-size: var(--moav-text-caption);
}

figcaption {
  display: flex;
  grid-area: caption;
  align-items: baseline;
  justify-content: space-between;
  margin-bottom: var(--moav-space-xs);
}

.scale {
  display: flex;
  grid-area: scale;
  flex-direction: column;
  justify-content: space-between;
  text-align: right;
  font-variant-numeric: tabular-nums;
  line-height: 1;
}

.scale .unlabelled {
  visibility: hidden;
}

.plot {
  display: block;
  grid-area: plot;
  width: 100%;
  height: 14rem;
  border-bottom: 1px solid rgba(var(--v-theme-on-surface), 0.45);
  border-left: 1px solid rgba(var(--v-theme-on-surface), 0.45);
  background: rgba(var(--v-theme-panel), 0.6);
}

.plot:focus-visible {
  outline: 2px solid rgb(var(--v-theme-primary));
  outline-offset: 2px;
}

.times {
  display: flex;
  grid-area: times;
  justify-content: space-between;
  font-variant-numeric: tabular-nums;
}

.readout {
  display: grid;
  grid-area: readout;
  grid-template-columns: repeat(auto-fill, minmax(min(100%, 13rem), 1fr));
  gap: var(--moav-space-xs) var(--moav-space-lg);
  margin: var(--moav-space-sm) 0 0;
  padding: 0;
  list-style: none;
}

.readout li {
  display: flex;
  align-items: center;
  gap: var(--moav-space-sm);
}

.readout svg {
  flex: none;
}

.who {
  display: grid;
  min-width: 0;
  margin-right: auto;
  line-height: 1.3;
}

.name {
  font-weight: 600;
}

.value {
  font-variant-numeric: tabular-nums;
  font-size: var(--moav-text-readout);
  font-weight: 600;
  line-height: 1.2;
}

.series {
  fill: none;
  stroke-width: 2;
  stroke-linecap: round;
  stroke-linejoin: round;
  vector-effect: non-scaling-stroke;
}

.key {
  stroke-width: 4;
}

.grid,
.crosshair {
  stroke: currentcolor;
  stroke-opacity: 0.14;
  vector-effect: non-scaling-stroke;
}

.grid.time {
  stroke-dasharray: 2 4;
}

.crosshair {
  stroke-opacity: 0.55;
}

/* The readouts stand beside the plot, level with the traces. */
@media (min-width: 1000px) {
  .live-chart {
    grid-template-areas:
      'caption caption readout'
      'scale plot readout'
      '. times readout';
    grid-template-columns: minmax(2.5rem, max-content) minmax(0, 1fr) 15rem;
  }

  .readout {
    grid-template-columns: minmax(0, 1fr);
    align-content: center;
    gap: var(--moav-space-sm);
    margin: 0 0 0 var(--moav-space-md);
  }
}
</style>
