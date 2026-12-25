import { createPinia } from 'pinia';
import { createApp } from 'vue';
import App from './App.vue';
import { resolveBaseUrl } from './config';
import { installPageLifecycle } from './lifecycle';
import { vuetify } from './plugins/vuetify';
import { useSessionStore } from './stores/session';

const app = createApp(App);
app.use(createPinia());
app.use(vuetify);
app.mount('#app');

const session = useSessionStore();
const options = { baseUrl: resolveBaseUrl(import.meta.env.VITE_MOAV_BASE_URL, window.location.origin) };
void session.start(options);
installPageLifecycle(window, session, options);
