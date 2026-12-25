<script setup lang="ts">
// One panel per stream (small multiples); panels of one unit share the value scale.
import { streamKeyToString } from '@moav/client';
import type { NumericBucket } from '@moav/client';
import { computed, ref, watch } from 'vue';
import { bucketDomain, plotBuckets, segments, valueText } from './model';
import type { Plot } from './model';
import { useHistoryStore } from './store';

const WIDTH = 600;
const HEIGHT = 120;
const PAD = 6;

const store = useHistoryStore();
const range = ref<{ readonly start: number; readonly end: number } | null>(null);
watch(
  () => store.result,
  () => (range.value = null),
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
    return { key, title: info.get(key)?.title ?? key, unit, domain, buckets, plots, runs: segments(plots) };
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

function describe(bucket: NumericBucket): string {
  const time = `${bucket.from} to ${bucket.to}`;
  if (!bucket.validCount || !bucket.minimum || !bucket.maximum) {
    return `${time}: empty`;
  }
  return `${time}: min ${valueText(bucket.minimum.observation)}, average ${bucket.average ?? ''}, max ${valueText(bucket.maximum.observation)}, ${bucket.validCount} values`;
}

function select(index: number, extend: boolean): void {
  const current = range.value;
  range.value =
    extend && current
      ? { start: Math.min(current.start, index), end: Math.max(current.end, index) }
      : { start: index, end: index };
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
  <v-card>
    <v-card-title>Numeric buckets</v-card-title>
    <v-card-text>
      <p class="mb-2">
        Line: average. Band: minimum to maximum. Hatched: empty bucket. Select a bucket (Shift extends the range) to
        zoom.
      </p>
      <figure v-for="panel in panels" :key="panel.key" class="mb-4" data-testid="history-chart">
        <figcaption>
          {{ panel.title }} · scale {{ panel.domain.min }} to {{ panel.domain.max }} {{ panel.unit }}
        </figcaption>
        <svg
          :viewBox="`0 ${-PAD} ${WIDTH} ${HEIGHT + 2 * PAD}`"
          class="history-chart"
          role="group"
          :aria-label="`Buckets of ${panel.title}`"
        >
          <defs>
            <pattern id="history-empty-bucket" width="6" height="6" patternUnits="userSpaceOnUse">
              <path d="M0 6 6 0" class="hatch" />
            </pattern>
          </defs>
          <line x1="0" :x2="WIDTH" :y1="HEIGHT" :y2="HEIGHT" class="axis" />
          <g v-for="(run, i) in panel.runs" :key="i">
            <polygon :points="band(run)" class="band" />
            <polyline :points="line(run)" class="average" />
          </g>
          <template v-for="plot in panel.plots" :key="plot.index">
            <line
              v-if="plot.y"
              :x1="middle(plot)"
              :x2="middle(plot)"
              :y1="plot.y.max"
              :y2="plot.y.min"
              class="spread"
            />
            <circle v-if="plot.y" :cx="middle(plot)" :cy="plot.y.average" r="2.5" class="point" />
            <rect
              :x="plot.x"
              :y="-PAD"
              :width="plot.width"
              :height="HEIGHT + 2 * PAD"
              class="hit"
              :class="{ empty: !plot.y, selected: isSelected(plot.index) }"
              role="button"
              tabindex="0"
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
        <details>
          <summary>Bucket table</summary>
          <v-table density="compact">
            <thead>
              <tr>
                <th>From</th>
                <th>Minimum</th>
                <th>Average</th>
                <th>Maximum</th>
                <th>Valid / total</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="bucket in panel.buckets" :key="bucket.from">
                <td>{{ bucket.from }}</td>
                <template v-if="bucket.minimum && bucket.maximum">
                  <td>{{ valueText(bucket.minimum.observation) }}</td>
                  <td>{{ bucket.average }}</td>
                  <td>{{ valueText(bucket.maximum.observation) }}</td>
                </template>
                <td v-else colspan="3">empty</td>
                <td>{{ bucket.validCount }} / {{ bucket.totalCount }}</td>
              </tr>
            </tbody>
          </v-table>
        </details>
      </figure>
      <p v-if="selected" data-testid="history-selected-range">Selected {{ selected.from }} – {{ selected.to }}</p>
      <v-btn
        variant="tonal"
        :disabled="!selected"
        data-testid="history-zoom"
        @click="selected && store.zoom(selected.from, selected.to)"
      >
        Zoom to raw observations
      </v-btn>
    </v-card-text>
  </v-card>
</template>

<style scoped>
.history-chart {
  display: block;
  width: 100%;
  height: auto;
}
.axis,
.hatch {
  stroke: rgba(var(--v-theme-on-surface), 0.3);
  stroke-width: 1;
}
.band {
  fill: rgba(var(--v-theme-primary), 0.18);
}
.average {
  fill: none;
  stroke: rgb(var(--v-theme-primary));
  stroke-width: 2;
}
.spread {
  stroke: rgba(var(--v-theme-primary), 0.4);
  stroke-width: 2;
}
.point {
  fill: rgb(var(--v-theme-primary));
}
.hit {
  fill: transparent;
  cursor: pointer;
}
.hit.empty {
  fill: url(#history-empty-bucket);
}
.hit:hover,
.hit:focus-visible,
.hit.selected {
  stroke: rgb(var(--v-theme-on-surface));
  stroke-width: 1;
}
</style>
