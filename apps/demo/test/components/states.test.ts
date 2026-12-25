import { createPinia } from 'pinia';
import { describe, expect, it } from 'vitest';
import { createSSRApp } from 'vue';
import type { Component } from 'vue';
import { renderToString } from 'vue/server-renderer';
import DegradedBanner from '../../src/components/DegradedBanner.vue';
import EmptyState from '../../src/components/EmptyState.vue';
import ErrorState from '../../src/components/ErrorState.vue';
import LoadingState from '../../src/components/LoadingState.vue';
import LiveView from '../../src/features/live/LiveView.vue';
import { useMoavStore } from '../../src/features/live/store';
import { vuetify } from '../../src/plugins/vuetify';

// Markup only; the retry click is covered in the browser (e2e/shell.spec.ts).
async function render(component: Component, props: Record<string, unknown>): Promise<string> {
  return renderToString(createSSRApp(component, props).use(vuetify));
}

describe('shared state components', () => {
  it('shows an empty state with its title and next step', async () => {
    const html = await render(EmptyState, { title: 'No streams', message: 'Pick a stream.' });
    expect(html).toContain('No streams');
    expect(html).toContain('Pick a stream.');
  });

  it('announces a loading state', async () => {
    const html = await render(LoadingState, {});
    expect(html).toContain('role="status"');
    expect(html).toContain('Loading…');
  });

  it('shows an error as an alert with a retry button', async () => {
    const html = await render(ErrorState, { message: 'It failed.' });
    expect(html).toContain('role="alert"');
    expect(html).toContain('It failed.');
    expect(html).toMatch(/<button[^>]*>[\s\S]*Retry/);
    expect(await render(ErrorState, { message: 'x', retryLabel: 'Resubscribe' })).toContain('Resubscribe');
  });

  it('announces a degraded banner without interrupting', async () => {
    const html = await render(DegradedBanner, { message: 'Partly working.' });
    expect(html).toContain('role="status"');
    expect(html).toContain('Partly working.');
  });

  it('offers to close the notice about removed selections', async () => {
    const pinia = createPinia();
    const app = createSSRApp(LiveView).use(pinia).use(vuetify);
    useMoavStore(pinia).notice = 'Removed from the selection.';
    const html = await renderToString(app);
    await useMoavStore(pinia).deactivate();
    const notice = html.slice(html.indexOf('data-testid="selection-notice"'));
    expect(notice.slice(0, notice.indexOf('class="layout'))).toContain('aria-label="Close"');
  });

  it('registers every component the workspaces need', () => {
    const app = createSSRApp({}).use(vuetify);
    for (const name of [
      'VTabs',
      'VTab',
      'VNavigationDrawer',
      'VDataTable',
      'VTextField',
      'VTextarea',
      'VSwitch',
      'VCheckbox',
      'VDialog',
      'VTooltip',
      'VProgressCircular',
      'VProgressLinear',
      'VList',
      'VExpansionPanels',
      'VSnackbar',
    ]) {
      expect(app.component(name), name).toBeDefined();
    }
  });
});
