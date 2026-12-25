<script setup lang="ts">
import EmptyState from '../../components/EmptyState.vue';
import ErrorState from '../../components/ErrorState.vue';
import LoadingState from '../../components/LoadingState.vue';
import { useSessionStore } from '../../stores/session';
import OperationList from './OperationList.vue';
import RequestList from './RequestList.vue';
import RequestView from './RequestView.vue';
import SubmitForm from './SubmitForm.vue';
import { useOperationsStore } from './store';

// Tracking belongs to the store, not to this view: it goes on while other workspaces are open.
const store = useOperationsStore();
const session = useSessionStore();
</script>

<template>
  <v-card class="mb-4">
    <v-card-title>Operations</v-card-title>
    <v-card-text>
      <ErrorState
        v-if="!session.catalog && session.catalogError"
        :message="`Catalog unavailable: ${session.catalogError}`"
        @retry="session.retryCatalog()"
      />
      <ErrorState
        v-else-if="store.operationsError"
        :message="`Operations unavailable: ${store.operationsError}`"
        class="mb-3"
        data-testid="operations-error"
        @retry="store.loadOperations()"
      />
      <LoadingState
        v-if="!store.operationsLoaded && !store.operationsError && !session.catalogError"
        message="Loading operations…"
      />
      <EmptyState
        v-else-if="store.operationsLoaded && !store.operations.length"
        message="No source declares an operation."
      />
      <v-row v-else-if="store.operationsLoaded">
        <v-col cols="12" md="5">
          <OperationList />
        </v-col>
        <v-col cols="12" md="7">
          <SubmitForm v-if="store.selected" :key="store.selectedKey ?? ''" />
          <EmptyState v-else message="Pick an operation to prepare a request." />
        </v-col>
      </v-row>
    </v-card-text>
  </v-card>

  <v-card>
    <v-card-title>Requests</v-card-title>
    <v-card-text>
      <v-alert v-if="store.trackingError" type="warning" variant="tonal" class="mb-3" data-testid="tracking-error">
        Live updates were interrupted and are being restored: {{ store.trackingError }}
      </v-alert>
      <v-row>
        <v-col cols="12" md="5">
          <RequestList />
        </v-col>
        <v-col cols="12" md="7">
          <RequestView />
        </v-col>
      </v-row>
    </v-card-text>
  </v-card>
</template>
