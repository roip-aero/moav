import { createPinia } from 'pinia';
import { createApp } from 'vue';
import App from './App.vue';
import { resolveBaseUrl } from './config';
import { vuetify } from './plugins/vuetify';
import { useMoavStore } from './stores/moav';

const app = createApp(App);
app.use(createPinia());
app.use(vuetify);
app.mount('#app');

const store = useMoavStore();
void store.start({ baseUrl: resolveBaseUrl(import.meta.env.VITE_MOAV_BASE_URL, window.location.origin) });
window.addEventListener('pagehide', () => {
  void store.stop();
});
