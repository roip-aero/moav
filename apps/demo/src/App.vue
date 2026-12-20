<script setup lang="ts">
import ConnectionStatus from './components/ConnectionStatus.vue';
import LiveSignal from './components/LiveSignal.vue';
import StreamPicker from './components/StreamPicker.vue';
</script>

<template>
  <v-app>
    <v-app-bar color="primary" density="comfortable">
      <v-app-bar-title>Moav live signals</v-app-bar-title>
      <template #append>
        <ConnectionStatus />
      </template>
    </v-app-bar>
    <v-main>
      <v-container max-width="1000">
        <StreamPicker class="mb-4" />
        <LiveSignal />
      </v-container>
    </v-main>
  </v-app>
</template>
