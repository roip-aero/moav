<script setup lang="ts">
import { computed } from 'vue';
import { useSessionStore } from '../stores/session';
import type { LinkStatus } from '../stores/session';
import type { StatusTone } from '../tokens';

const session = useSessionStore();

const TONES: Record<LinkStatus, StatusTone> = {
  connecting: 'info',
  connected: 'success',
  interrupted: 'warning',
  disconnected: 'error',
};

const color = computed(() => TONES[session.linkStatus]);
</script>

<template>
  <div class="d-flex align-center ga-2 mr-2">
    <v-chip
      :color="`rail-${color}`"
      variant="flat"
      class="moav-lamp"
      :class="`moav-lamp-${color}`"
      size="small"
      role="status"
      data-testid="connection-state"
      :data-sdk-state="session.connectionState"
      :title="`SDK connection state: ${session.connectionState}`"
    >
      {{ session.linkStatus }}
    </v-chip>
    <v-btn
      v-if="session.baseUrl !== null && session.linkStatus === 'disconnected'"
      size="small"
      data-testid="reconnect"
      @click="session.reconnect()"
    >
      Reconnect
    </v-btn>
  </div>
</template>
