<script setup lang="ts">
// One panel per stream (small multiples); panels of one unit share the value scale.
import { streamKeyToString } from '@moav/client';
import type { NumericBucket } from '@moav/client';
import { computed, ref, watch } from 'vue';
import ScrollArea from '../../components/ScrollArea.vue';
import SectionCard from '../../components/SectionCard.vue';
import TimeStamp from '../../components/TimeStamp.vue';
import { formatAxis, formatClock, formatCount, formatTimestamp } from '../../format';
import { bucketDomain, plotBuckets, segments, valueText } from './model';
import type { Plot } from './model';
import { useHistoryStore } from './store';

const WIDTH = 600;
const HEIGHT = 120;
const PAD = 6;

const store = useHistoryStore();
const range = ref<{ readonly start: number; readonly end: number } | null>(null);
/** One bucket per chart is in the tab order; the arrow keys move between buckets. */
const cursor = ref(0);
/** The bucket a range is extended from, so that it can also shrink again. */
let anchor = 0;
watch(
  () => store.result,
  () => {
    range.value = null;
    cursor.value = 0;
  },
);

const panels = computed(() => {
  const series = store.result?.page.items ?? [];
  const info = new Map(store.options.map((o) => [o.value, o]));
  const unitOf = (key: string): string => info.get(key)?.signal.unit ?? '';
  return series.map((s) => {
    const key = streamKeyToString(s.stream);
    const unit = unitOf(key);
    const buckets = s.buckets ?? [];
    const domain = bucketDomain(
      series
        .filter((other) => unitOf(streamKeyToString(other.stream)) === unit)
        .flatMap((other) => other.buckets ?? []),
    );
    const plots = plotBuckets(buckets, domain, WIDTH, HEIGHT);
    return { key, title: info.get(key)?.title ?? key, domain, buckets, plots, runs: segments(plots) };
  });
});

function middle(plot: Plot): number {
  return plot.x + plot.width / 2;
}

function band(run: readonly Plot[]): string {
  const top = run.map((p) => `${middle(p)},${p.y?.max ?? 0}`);
  const bottom = run.map((p) => `${middle(p)},${p.y?.min ?? 0}`).reverse();
  return [...top, ...bottom].join(' ');
}

function line(run: readonly Plot[]): string {
  return run.map((p) => `${middle(p)},${p.y?.average ?? 0}`).join(' ');
}

/** An average has more digits than the measurements behind it; the tooltip of its table cell has them all. */
function averageText(bucket: NumericBucket): string {
  return bucket.average === undefined || bucket.average === null ? '' : formatAxis(Number(bucket.average));
}

function describe(bucket: NumericBucket): string {
  const time = `${formatTimestamp(bucket.from)} to ${formatTimestamp(bucket.to, true)}`;
  if (!bucket.validCount || !bucket.minimum || !bucket.maximum) {
    return `${time}: empty`;
  }
  return `${time}: min ${valueText(bucket.minimum.observation)}, average ${averageText(bucket)}, max ${valueText(bucket.maximum.observation)}, ${formatCount(bucket.validCount)} values`;
}

function select(index: number, extend: boolean): void {
  cursor.value = index;
  if (!extend || !range.value) anchor = index;
  range.value = { start: Math.min(anchor, index), end: Math.max(anchor, index) };
}

interface PlotElement {
  querySelectorAll(selector: string): ArrayLike<{ focus(): void }>;
}

function move(event: { key: string; shiftKey: boolean; preventDefault(): void }, plot: unknown, count: number): void {
  const steps: Record<string, number> = { ArrowLeft: cursor.value - 1, ArrowRight: cursor.value + 1, Home: 0 };
  const target = event.key === 'End' ? count - 1 : steps[event.key];
  if (target === undefined) return;
  event.preventDefault();
  const index = Math.min(Math.max(target, 0), count - 1);
  // A range started from the keyboard begins at the bucket that had the focus.
  if (event.shiftKey && !range.value) select(cursor.value, false);
  cursor.value = index;
  if (event.shiftKey) select(index, true);
  (plot as PlotElement).querySelectorAll('[role="button"]')[index]?.focus();
}

const selected = computed(() => {
  const buckets = panels.value[0]?.buckets ?? [];
  const current = range.value;
  const first = current ? buckets[current.start] : undefined;
  const last = current ? buckets[current.end] : undefined;
  return first && last ? { from: first.from, to: last.to } : null;
});

function isSelected(index: number): boolean {
  return range.value !== null && index >= range.value.start && index <= range.value.end;
}
</script>

<template>
  <SectionCard title="Numeric buckets">
    <template #actions>
      <v-btn
        size="small"
        color="primary"
        variant="flat"
        :disabled="!selected"
        data-testid="history-zoom"
        @click="selected && store.zoom(selected.from, selected.to)"
      >
        Zoom to raw observations
      </v-btn>
    </template>
    <p class="help moav-muted moav-caption">
      The line is the average, the band runs from minimum to maximum, and hatching marks empty buckets. Select a bucket
      to zoom in; hold Shift to extend the range.
    </p>
    <p class="help selection moav-caption" role="status" data-testid="history-selected-range">
      <template v-if="selected">
        Selected {{ formatTimestamp(selected.from) }} to {{ formatTimestamp(selected.to, true) }}
      </template>
    </p>
    <figure v-for="panel in panels" :key="panel.key" data-testid="history-chart">
      <figcaption>{{ panel.title }}</figcaption>
      <div class="scale moav-muted" aria-hidden="true">
        <span>{{ formatAxis(panel.domain.max) }}</span>
        <span>{{ formatAxis((panel.domain.max + panel.domain.min) / 2) }}</span>
        <span>{{ formatAxis(panel.domain.min) }}</span>
      </div>
      <svg
        :viewBox="`0 ${-PAD} ${WIDTH} ${HEIGHT + 2 * PAD}`"
        class="history-chart"
        role="group"
        :aria-label="`Buckets of ${panel.title}`"
        @keydown="move($event, $event.currentTarget, panel.plots.length)"
      >
        <defs>
          <pattern id="history-empty-bucket" width="6" height="6" patternUnits="userSpaceOnUse">
            <path d="M0 6 6 0" class="hatch" />
          </pattern>
        </defs>
        <line x1="0" :x2="WIDTH" y1="0" y2="0" class="axis" />
        <line x1="0" :x2="WIDTH" :y1="HEIGHT / 2" :y2="HEIGHT / 2" class="axis" />
        <line x1="0" :x2="WIDTH" :y1="HEIGHT" :y2="HEIGHT" class="axis base" />
        <line x1="0" x2="0" y1="0" :y2="HEIGHT" class="axis base" />
        <line
          v-for="quarter in [1, 2, 3]"
          :key="quarter"
          :x1="(WIDTH * quarter) / 4"
          :x2="(WIDTH * quarter) / 4"
          y1="0"
          :y2="HEIGHT"
          class="axis quarter"
        />
        <g v-for="(run, i) in panel.runs" :key="i">
          <polygon :points="band(run)" class="band" />
          <polyline :points="line(run)" class="average" />
          <!-- A bucket without neighbours has no line. -->
          <circle v-if="run.length === 1 && run[0]" :cx="middle(run[0])" :cy="run[0].y?.average" r="2" class="point" />
        </g>
        <template v-for="plot in panel.plots" :key="plot.index">
          <line v-if="plot.y" :x1="middle(plot)" :x2="middle(plot)" :y1="plot.y.max" :y2="plot.y.min" class="spread" />
          <rect
            :x="plot.x"
            :y="-PAD"
            :width="plot.width"
            :height="HEIGHT + 2 * PAD"
            class="hit"
            :class="{ empty: !plot.y, selected: isSelected(plot.index) }"
            role="button"
            :tabindex="plot.index === cursor ? 0 : -1"
            :aria-pressed="isSelected(plot.index)"
            :aria-label="describe(panel.buckets[plot.index]!)"
            data-testid="history-bucket"
            :data-empty="!plot.y"
            @click="select(plot.index, $event.shiftKey)"
            @keydown.enter.prevent="select(plot.index, $event.shiftKey)"
            @keydown.space.prevent="select(plot.index, $event.shiftKey)"
          >
            <title>{{ describe(panel.buckets[plot.index]!) }}</title>
          </rect>
        </template>
      </svg>
      <div v-if="panel.buckets.length" class="times moav-muted">
        <span>{{ formatClock(Date.parse(panel.buckets[0]!.from)) }}</span>
        <span>{{ formatClock(Date.parse(panel.buckets.at(-1)!.to)) }}</span>
      </div>
      <details>
        <summary class="moav-muted">Bucket table</summary>
        <ScrollArea :label="`Buckets of ${panel.title} as a table`" max-height="16rem">
          <table class="moav-table">
            <thead>
              <tr>
                <th scope="col">From</th>
                <th scope="col" class="number">Minimum</th>
                <th scope="col" class="number">Average</th>
                <th scope="col" class="number">Maximum</th>
                <th scope="col" class="number">Valid / total</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="bucket in panel.buckets" :key="bucket.from">
                <td><TimeStamp :value="bucket.from" /></td>
                <template v-if="bucket.minimum && bucket.maximum">
                  <td class="number">{{ valueText(bucket.minimum.observation) }}</td>
                  <td class="number" :title="String(bucket.average)">{{ averageText(bucket) }}</td>
                  <td class="number">{{ valueText(bucket.maximum.observation) }}</td>
                </template>
                <td v-else colspan="3" class="moav-muted">empty</td>
                <td class="number">{{ formatCount(bucket.validCount) }} / {{ formatCount(bucket.totalCount) }}</td>
              </tr>
            </tbody>
          </table>
        </ScrollArea>
      </details>
    </figure>
  </SectionCard>
</template>

<style scoped>
.help {
  margin: 0;
}

/* Keeps its line, so selecting a bucket does not move the charts. */
.selection {
  min-height: 2em;
}

figure {
  display: grid;
  grid-template-areas:
    'caption caption'
    'scale plot'
    '. times'
    '. table';
  grid-template-columns: 2.75rem minmax(0, 1fr);
  column-gap: var(--moav-space-sm);
  margin: 0;
  font-size: var(--moav-text-caption);
}

figure + figure {
  margin-top: var(--moav-space-md);
}

figcaption {
  grid-area: caption;
  margin-bottom: var(--moav-space-xs);
  font-family: var(--moav-font-display);
  font-size: var(--moav-text-body);
  font-weight: 600;
}

.scale {
  display: flex;
  grid-area: scale;
  flex-direction: column;
  justify-content: space-between;
  text-align: right;
  font-variant-numeric: tabular-nums;
}

.times {
  display: flex;
  grid-area: times;
  justify-content: space-between;
  font-variant-numeric: tabular-nums;
}

details {
  grid-area: table;
  min-width: 0;
}

.history-chart {
  display: block;
  grid-area: plot;
  width: 100%;
  height: auto;
}

.axis {
  stroke: rgba(var(--v-theme-on-surface), 0.16);
  stroke-width: 1;
}

.base {
  stroke: rgba(var(--v-theme-on-surface), 0.45);
}

.quarter {
  stroke-dasharray: 2 4;
}

.hatch {
  stroke: rgba(var(--v-theme-on-surface), 0.13);
  stroke-width: 1;
}

.band {
  fill: rgba(var(--v-theme-series-1), 0.2);
}

.average {
  fill: none;
  stroke: rgb(var(--v-theme-series-1));
  stroke-width: 2;
  stroke-linejoin: round;
}

.spread {
  stroke: rgba(var(--v-theme-series-1), 0.45);
  stroke-width: 2;
}

.point {
  fill: rgb(var(--v-theme-series-1));
}

.hit {
  fill: transparent;
  cursor: pointer;
}

.hit.empty {
  fill: url(#history-empty-bucket);
}

.hit:hover,
.hit.selected {
  fill: rgba(var(--v-theme-primary), 0.2);
}

.hit:focus-visible {
  outline: none;
  stroke: rgb(var(--v-theme-primary));
  stroke-width: 2.5;
}
</style>
