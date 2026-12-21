import { createPinia } from 'pinia';
import { createApp } from 'vue';
import App from './App.vue';
import { resolveBaseUrl } from './config';
import { installPageLifecycle } from './lifecycle';
import { vuetify } from './plugins/vuetify';
import { useMoavStore } from './stores/moav';

const app = createApp(App);
app.use(createPinia());
app.use(vuetify);
app.mount('#app');

const store = useMoavStore();
const options = { baseUrl: resolveBaseUrl(import.meta.env.VITE_MOAV_BASE_URL, window.location.origin) };
void store.start(options);
installPageLifecycle(window, store, options);
