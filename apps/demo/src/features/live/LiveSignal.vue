<script setup lang="ts">
import { streamKeyToString } from '@moav/client';
import { computed } from 'vue';
import EmptyState from '../../components/EmptyState.vue';
import ErrorState from '../../components/ErrorState.vue';
import LoadingState from '../../components/LoadingState.vue';
import { formatLocalTime } from '../../format';
import { followSelectedStream } from './followSelectedStream';
import { useMoavStore } from './store';

const store = useMoavStore();

// This view owns the subscription: it follows the selection and releases it when unmounted.
followSelectedStream(store);

interface Row {
  readonly label: string;
  readonly testId: string;
  readonly value: string;
  readonly detail?: string;
}

const rows = computed<Row[]>(() => {
  const o = store.latest;
  const value = store.displayedValue;
  if (!o || value === null) {
    return [];
  }
  const state = store.snapshotState;
  return [
    { label: 'Provider', testId: 'provider-id', value: o.providerId },
    { label: 'Entity', testId: 'entity-id', value: o.entityId ?? '(none)' },
    { label: 'Signal', testId: 'signal-id', value: o.signalId },
    { label: 'Value', testId: 'value', value },
    {
      label: 'Source timestamp',
      testId: 'source-timestamp',
      value: o.sourceTimestamp ?? '(not provided)',
      detail: formatLocalTime(o.sourceTimestamp),
    },
    {
      label: 'Received timestamp',
      testId: 'received-timestamp',
      value: o.receivedTimestamp,
      detail: formatLocalTime(o.receivedTimestamp),
    },
    { label: 'Ingestion sequence', testId: 'ingestion-sequence', value: o.ingestionSequence },
    { label: 'Availability', testId: 'availability', value: o.availability },
    { label: 'Validity', testId: 'validity', value: o.validity },
    {
      label: 'Freshness',
      testId: 'freshness',
      value: state?.freshness ?? 'unknown',
      ...(state ? { detail: `at snapshot, evaluated ${state.evaluatedAt}` } : {}),
    },
    { label: 'Flags', testId: 'flags', value: o.flags.length ? o.flags.join(', ') : 'none' },
  ];
});
</script>

<template>
  <v-card>
    <v-card-title class="d-flex align-center flex-wrap ga-2">
      Live value
      <v-chip size="small" data-testid="stream-status">{{ store.streamStatus }}</v-chip>
      <v-chip v-if="store.stale" size="small" color="warning" data-testid="stale">
        stale: last value before the subscription ended
      </v-chip>
      <span v-if="store.stream" class="text-body-2 text-medium-emphasis ml-auto" data-testid="stream-key">
        {{ streamKeyToString(store.stream) }}
      </span>
    </v-card-title>
    <v-card-text>
      <v-alert v-if="store.notice" type="info" variant="tonal" class="mb-3" data-testid="stream-notice">
        {{ store.notice }}
      </v-alert>
      <v-alert
        v-if="store.streamStatus === 'waitingForCatalog'"
        type="warning"
        variant="tonal"
        class="mb-3"
        data-testid="catalog-pending"
      >
        Waiting for the catalog to be revalidated before subscribing again{{
          store.catalogError ? `: ${store.catalogError}` : '.'
        }}
        <template #append>
          <v-btn variant="text" @click="store.retryCatalog()">Retry</v-btn>
        </template>
      </v-alert>
      <ErrorState
        v-if="store.streamError"
        :message="store.streamError"
        retry-label="Resubscribe"
        class="mb-3"
        data-testid="stream-error"
        @retry="store.retryStream()"
      />
      <EmptyState
        v-if="!store.stream"
        message="Pick a source, an entity and a numeric signal to see live values."
        data-testid="no-stream"
      />
      <LoadingState v-else-if="rows.length === 0" message="Waiting for data…" data-testid="waiting" />
      <v-table v-else density="compact">
        <tbody>
          <tr v-for="row in rows" :key="row.testId">
            <th scope="row" class="text-left">{{ row.label }}</th>
            <td>
              <code :data-testid="row.testId">{{ row.value }}</code>
              <span v-if="row.detail" class="ml-2 text-medium-emphasis">{{ row.detail }}</span>
            </td>
          </tr>
          <tr>
            <th scope="row" class="text-left">Updates received</th>
            <td>
              <code data-testid="update-count">{{ store.updates }}</code>
            </td>
          </tr>
        </tbody>
      </v-table>
    </v-card-text>
  </v-card>
</template>
