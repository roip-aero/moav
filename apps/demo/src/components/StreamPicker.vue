<script setup lang="ts">
import { useMoavStore } from '../stores/moav';

const store = useMoavStore();

function asId(value: unknown): string | null {
  return typeof value === 'string' ? value : null;
}
</script>

<template>
  <v-card>
    <v-card-title class="d-flex align-center">
      Stream
      <v-chip v-if="store.catalog" class="ml-auto" size="small" data-testid="catalog-revision">
        catalog {{ store.catalog.revision }}
      </v-chip>
    </v-card-title>
    <v-card-text>
      <v-alert v-if="store.catalogError" type="error" variant="tonal" class="mb-3" data-testid="catalog-error">
        Catalog unavailable: {{ store.catalogError }}
        <template #append>
          <v-btn variant="text" @click="store.retryCatalog()">Retry</v-btn>
        </template>
      </v-alert>
      <v-alert v-if="store.connectionError" type="warning" variant="tonal" class="mb-3" data-testid="connection-error">
        {{ store.connectionError }}
      </v-alert>
      <v-row>
        <v-col cols="12" md="4">
          <v-select
            label="Source"
            :items="store.sources"
            :model-value="store.selection.providerId"
            :disabled="!store.catalog"
            no-data-text="No sources in the catalog"
            data-testid="source-select"
            @update:model-value="store.selectSource(asId($event))"
          />
        </v-col>
        <v-col cols="12" md="4">
          <v-select
            label="Entity"
            :items="store.entities"
            :model-value="store.selection.entityId"
            :disabled="!store.catalog || !store.entityRequired"
            :hint="store.entityRequired ? '' : 'This signal is not entity-scoped'"
            persistent-hint
            no-data-text="No entities for this source"
            data-testid="entity-select"
            @update:model-value="store.selectEntity(asId($event))"
          />
        </v-col>
        <v-col cols="12" md="4">
          <v-select
            label="Numeric signal"
            :items="store.signals"
            :model-value="store.selection.signalId"
            :disabled="!store.catalog"
            no-data-text="No numeric signals for this source"
            data-testid="signal-select"
            @update:model-value="store.selectSignal(asId($event))"
          />
        </v-col>
      </v-row>
    </v-card-text>
  </v-card>
</template>
