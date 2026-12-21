<script setup lang="ts">
import { computed } from 'vue';
import { useMoavStore } from '../stores/moav';
import type { LinkStatus } from '../stores/moav';

const store = useMoavStore();

const COLORS: Record<LinkStatus, string> = {
  connecting: 'info',
  connected: 'success',
  interrupted: 'warning',
  disconnected: 'error',
};

const color = computed(() => COLORS[store.linkStatus]);
</script>

<template>
  <div class="d-flex align-center ga-2 mr-2">
    <v-chip
      :color="color"
      variant="flat"
      data-testid="connection-state"
      :data-sdk-state="store.connectionState"
      :title="`SDK connection state: ${store.connectionState}`"
    >
      {{ store.linkStatus }}
    </v-chip>
    <v-btn
      v-if="store.baseUrl !== null && store.linkStatus === 'disconnected'"
      variant="outlined"
      size="small"
      data-testid="reconnect"
      @click="store.reconnect()"
    >
      Reconnect
    </v-btn>
  </div>
</template>
