<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { useDisplay } from 'vuetify';
import DegradedBanner from './components/DegradedBanner.vue';
import EmptyState from './components/EmptyState.vue';
import ConnectionStatus from './shell/ConnectionStatus.vue';
import { degradation, healthSummary } from './shell/health';
import { useThemePreference } from './shell/useThemePreference';
import { useWorkspace } from './shell/useWorkspace';
import { workspaces } from './shell/workspaces';
import { useSessionStore } from './stores/session';
import { healthTone, tokenCssVariables } from './tokens';

const session = useSessionStore();
const { theme, toggle } = useThemePreference();
const current = useWorkspace(workspaces);

// The navigation is permanent from 960 px (Vuetify's `md`) and a drawer below.
const { mdAndUp } = useDisplay();
const drawerOpen = ref(false);
watch([mdAndUp, () => current.value?.id], () => {
  drawerOpen.value = false;
});

const variables = tokenCssVariables();
const nextTheme = computed(() => (theme.value === 'dark' ? 'light' : 'dark'));
const banner = computed(() => {
  if (session.started && (session.linkStatus === 'interrupted' || session.linkStatus === 'disconnected')) {
    return `Connection ${session.linkStatus}: what is shown may be out of date.`;
  }
  return degradation(session.health);
});

// Sun and moon, for the theme the button switches to.
const THEME_ICONS = {
  light:
    'M12 7a5 5 0 1 1 0 10 5 5 0 0 1 0-10m-1-6h2v4h-2V1m0 18h2v4h-2v-4M1 11h4v2H1v-2m18 0h4v2h-4v-2M3.5 4.9l1.4-1.4 2.8 2.8-1.4 1.4-2.8-2.8m12.8 12.8 1.4-1.4 2.8 2.8-1.4 1.4-2.8-2.8M19.1 3.5l1.4 1.4-2.8 2.8-1.4-1.4 2.8-2.8M6.3 16.3l1.4 1.4-2.8 2.8-1.4-1.4 2.8-2.8Z',
  dark: 'M12 3a9 9 0 1 0 9 9c0-.5 0-.9-.1-1.4A5.4 5.4 0 0 1 13.4 3.1C12.9 3 12.5 3 12 3Z',
};
</script>

<template>
  <v-app :style="variables">
    <v-app-bar density="comfortable" border="b" flat>
      <v-app-bar-nav-icon
        v-if="!mdAndUp"
        aria-label="Workspaces menu"
        aria-controls="workspace-navigation"
        :aria-expanded="drawerOpen"
        data-testid="nav-toggle"
        @click="drawerOpen = !drawerOpen"
      />
      <v-app-bar-title>Moav</v-app-bar-title>
      <template #append>
        <v-chip
          class="mr-2 d-none d-sm-inline-flex"
          :color="healthTone(session.health?.status)"
          variant="tonal"
          data-testid="health-summary"
        >
          {{ healthSummary(session.health) }}
        </v-chip>
        <ConnectionStatus />
        <v-btn
          :icon="THEME_ICONS[nextTheme]"
          variant="text"
          :aria-label="`Switch to ${nextTheme} theme`"
          :title="`Switch to ${nextTheme} theme`"
          data-testid="theme-toggle"
          @click="toggle()"
        />
      </template>
    </v-app-bar>
    <v-navigation-drawer
      id="workspace-navigation"
      :model-value="mdAndUp || drawerOpen"
      :permanent="mdAndUp"
      :temporary="!mdAndUp"
      width="220"
      aria-label="Workspaces"
      @update:model-value="drawerOpen = !mdAndUp && $event"
      @keydown.esc="drawerOpen = false"
    >
      <v-list nav>
        <v-list-item
          v-for="workspace in workspaces"
          :key="workspace.id"
          :href="`#/${workspace.id}`"
          :prepend-icon="workspace.icon"
          :title="workspace.title"
          :active="workspace.id === current?.id"
          :aria-current="workspace.id === current?.id ? 'page' : undefined"
          @click="drawerOpen = false"
        />
      </v-list>
    </v-navigation-drawer>
    <v-main>
      <v-container max-width="1000">
        <DegradedBanner v-if="banner" :message="banner" class="mb-4" data-testid="degraded-banner" />
        <component :is="current.component" v-if="current" :key="current.id" />
        <EmptyState v-else message="No workspaces are installed." />
      </v-container>
    </v-main>
  </v-app>
</template>
