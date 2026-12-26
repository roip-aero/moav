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
import { healthTone } from './tokens';

const session = useSessionStore();
const { theme, toggle } = useThemePreference();
const current = useWorkspace(workspaces);

// The navigation is permanent from 960 px (Vuetify's `md`) and a drawer below.
const { mdAndUp } = useDisplay();
const drawerOpen = ref(false);
watch([mdAndUp, () => current.value?.id], () => {
  drawerOpen.value = false;
});
watch(
  () => current.value?.title,
  (title) => {
    globalThis.document.title = title ? `${title} | Moav` : 'Moav';
  },
  { immediate: true },
);

const nextTheme = computed(() => (theme.value === 'dark' ? 'light' : 'dark'));
const banner = computed(() => {
  if (session.started && (session.linkStatus === 'interrupted' || session.linkStatus === 'disconnected')) {
    return `Connection ${session.linkStatus}: what is shown may be out of date.`;
  }
  return degradation(session.health, session.catalog?.sources);
});

const content = ref<{ $el: { focus(): void } } | null>(null);
/** A link to `#content` would be taken for a workspace address. */
function skipToContent(): void {
  content.value?.$el.focus();
}

// Sun and moon, for the theme the button switches to.
const THEME_ICONS = {
  light:
    'M12 7a5 5 0 1 1 0 10 5 5 0 0 1 0-10m-1-6h2v4h-2V1m0 18h2v4h-2v-4M1 11h4v2H1v-2m18 0h4v2h-4v-2M3.5 4.9l1.4-1.4 2.8 2.8-1.4 1.4-2.8-2.8m12.8 12.8 1.4-1.4 2.8 2.8-1.4 1.4-2.8-2.8M19.1 3.5l1.4 1.4-2.8 2.8-1.4-1.4 2.8-2.8M6.3 16.3l1.4 1.4-2.8 2.8-1.4-1.4 2.8-2.8Z',
  dark: 'M12 3a9 9 0 1 0 9 9c0-.5 0-.9-.1-1.4A5.4 5.4 0 0 1 13.4 3.1C12.9 3 12.5 3 12 3Z',
};
/** A combined catalog has a hash for its revision, of which the start is enough; a name is shown whole. */
function shortRevision(revision: string): string {
  return revision.length > 24 ? revision.slice(0, 12) : revision;
}
</script>

<template>
  <v-app>
    <button type="button" class="skip" @click="skipToContent">Skip to content</button>
    <v-navigation-drawer
      id="workspace-navigation"
      color="rail"
      :model-value="mdAndUp || drawerOpen"
      :permanent="mdAndUp"
      :temporary="!mdAndUp"
      width="208"
      aria-label="Workspaces"
      @update:model-value="drawerOpen = !mdAndUp && $event"
      @keydown.esc="drawerOpen = false"
    >
      <div class="brand moav-display">
        <!-- A strip chart: three traces, one of them with a gap. -->
        <svg viewBox="-4 -6 36 32" width="36" height="32" aria-hidden="true">
          <rect x="-4" y="-6" width="36" height="32" rx="7" />
          <path d="M1 5h6l3-3 4 5 4-3h9" />
          <path d="M1 11h9m6 0h11" />
          <path d="M1 17h5l4-3 5 4 4-2h8" />
        </svg>
        Moav
      </div>
      <ul class="nav">
        <li v-for="workspace in workspaces" :key="workspace.id">
          <a
            :href="`#/${workspace.id}`"
            :aria-current="workspace.id === current?.id ? 'page' : undefined"
            @click="drawerOpen = false"
          >
            <v-icon :icon="workspace.icon" size="20" aria-hidden="true" />
            {{ workspace.title }}
          </a>
        </li>
      </ul>
    </v-navigation-drawer>
    <v-app-bar color="rail" height="56" flat aria-label="Application">
      <v-app-bar-nav-icon
        v-if="!mdAndUp"
        aria-label="Workspaces menu"
        aria-controls="workspace-navigation"
        :aria-expanded="drawerOpen"
        data-testid="nav-toggle"
        @click="drawerOpen = !drawerOpen"
      />
      <span v-if="!mdAndUp" class="bar-brand moav-display">Moav</span>
      <p class="facts moav-caption">
        <span v-if="session.catalog" :title="session.catalog.revision" data-testid="catalog-revision">
          Catalog <code>{{ shortRevision(session.catalog.revision) }}</code>
        </span>
        <span class="d-none d-lg-inline">All times are UTC</span>
      </p>
      <template #append>
        <v-chip
          class="mr-2 d-none d-sm-inline-flex moav-lamp"
          :class="`moav-lamp-${healthTone(session.health?.status)}`"
          :color="`rail-${healthTone(session.health?.status)}`"
          variant="tonal"
          size="small"
          data-testid="health-summary"
        >
          {{ healthSummary(session.health) }}
        </v-chip>
        <ConnectionStatus />
        <v-btn
          :icon="THEME_ICONS[nextTheme]"
          variant="text"
          size="small"
          :aria-label="`Switch to ${nextTheme} theme`"
          :title="`Switch to ${nextTheme} theme`"
          data-testid="theme-toggle"
          @click="toggle()"
        />
      </template>
    </v-app-bar>
    <v-main ref="content" tabindex="-1" class="content" aria-label="Workspace content">
      <div class="page">
        <DegradedBanner v-if="banner" :message="banner" class="mb-4" data-testid="degraded-banner" />
        <component :is="current.component" v-if="current" :key="current.id" />
        <EmptyState v-else title="No workspaces" message="This build of the application contains no workspaces." />
      </div>
    </v-main>
  </v-app>
</template>

<style scoped>
.skip {
  position: fixed;
  top: var(--moav-space-sm);
  left: var(--moav-space-sm);
  z-index: 3000;
  padding: var(--moav-space-sm) var(--moav-space-md);
  border-radius: var(--moav-radius-control);
  background: rgb(var(--v-theme-primary));
  color: rgb(var(--v-theme-on-primary));
  transform: translateY(-200%);
}

.skip:focus-visible {
  transform: none;
}

.brand {
  display: flex;
  align-items: center;
  gap: var(--moav-space-sm);
  height: 56px;
  padding: 0 var(--moav-space-md);
  font-size: 1.375rem;
  font-weight: 700;
  letter-spacing: 0.03em;
}

.brand rect {
  fill: rgba(var(--v-theme-rail-accent), 0.14);
}

.brand path {
  fill: none;
  stroke: rgb(var(--v-theme-rail-accent));
  stroke-width: 1.75;
  stroke-linejoin: round;
}

.nav {
  margin: var(--moav-space-md) 0 0;
  padding: 0 var(--moav-space-sm);
  list-style: none;
}

/* The open workspace is lit: a lamp bar on its left and a tinted tab. */
.nav a {
  display: flex;
  align-items: center;
  gap: var(--moav-space-md);
  min-height: 44px;
  margin-bottom: var(--moav-space-xs);
  padding: 0 var(--moav-space-md);
  border-left: 3px solid transparent;
  border-radius: var(--moav-radius-control);
  color: inherit;
  font-weight: 500;
  text-decoration: none;
}

.nav a:hover {
  background: rgba(var(--v-theme-on-rail), 0.1);
}

.nav a[aria-current] {
  border-left-color: rgb(var(--v-theme-rail-accent));
  background: rgba(var(--v-theme-rail-accent), 0.16);
  font-weight: 700;
}

.nav a[aria-current] .v-icon {
  color: rgb(var(--v-theme-rail-accent));
}

.bar-brand {
  font-size: var(--moav-text-title);
  font-weight: 700;
}

.facts {
  color: rgba(var(--v-theme-on-rail), 0.8);
  display: flex;
  gap: var(--moav-space-lg);
  min-width: 0;
  margin: 0;
  padding-left: var(--moav-space-lg);
  white-space: nowrap;
  overflow: hidden;
}

@media (max-width: 599px) {
  .facts {
    display: none;
  }
}

.content:focus {
  outline: none;
}

.page {
  max-width: 1520px;
  margin: 0 auto;
  padding: var(--moav-space-lg);
}

@media (max-width: 599px) {
  .page {
    padding: var(--moav-space-md);
  }
}
</style>
