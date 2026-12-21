import 'vuetify/styles';
import { createVuetify } from 'vuetify';
import { VAlert } from 'vuetify/components/VAlert';
import { VApp } from 'vuetify/components/VApp';
import { VAppBar, VAppBarTitle } from 'vuetify/components/VAppBar';
import { VBtn } from 'vuetify/components/VBtn';
import { VCard, VCardText, VCardTitle } from 'vuetify/components/VCard';
import { VChip } from 'vuetify/components/VChip';
import { VCol, VContainer, VRow } from 'vuetify/components/VGrid';
import { VMain } from 'vuetify/components/VMain';
import { VSelect } from 'vuetify/components/VSelect';
import { VTable } from 'vuetify/components/VTable';
import { aliases, mdi } from 'vuetify/iconsets/mdi-svg';

/** Vuetify with only the components this application uses, and the built-in SVG icon aliases (no icon font). */
export const vuetify = createVuetify({
  components: {
    VAlert,
    VApp,
    VAppBar,
    VAppBarTitle,
    VBtn,
    VCard,
    VCardText,
    VCardTitle,
    VChip,
    VCol,
    VContainer,
    VMain,
    VRow,
    VSelect,
    VTable,
  },
  icons: { defaultSet: 'mdi', aliases, sets: { mdi } },
});
