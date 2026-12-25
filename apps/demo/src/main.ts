import { createPinia } from 'pinia';
import { createApp } from 'vue';
import App from './App.vue';
import { resolveBaseUrl } from './config';
import { installPageLifecycle } from './lifecycle';
import { vuetify } from './plugins/vuetify';
import { useSessionStore } from './stores/session';
import { useTimelineStore } from './stores/timeline';
import { tokenCssVariables } from './tokens';
import './styles.css';

// On the root, so menus and dialogs that Vuetify renders outside the application element have them too.
for (const [name, value] of Object.entries(tokenCssVariables())) {
  document.documentElement.style.setProperty(name, value);
}

const app = createApp(App);
app.use(createPinia());
app.use(vuetify);
app.mount('#app');

const session = useSessionStore();
const options = { baseUrl: resolveBaseUrl(import.meta.env.VITE_MOAV_BASE_URL, window.location.origin) };
// The connection timeline records from here on, whichever workspace is opened first.
useTimelineStore();
void session.start(options);
installPageLifecycle(window, session, options);
