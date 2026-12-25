import { onScopeDispose, ref, watch } from 'vue';
import { useTheme } from 'vuetify';
import { useSessionStore } from '../stores/session';
import { createThemePreference } from '../theme';
import type { PreferenceStorage, ThemeName } from '../theme';

function localStorageOrNone(): PreferenceStorage | undefined {
  try {
    return window.localStorage;
  } catch {
    return undefined;
  }
}

/** Applies the theme preference to Vuetify and returns the current theme with its toggle. */
export function useThemePreference() {
  const session = useSessionStore();
  const vuetifyTheme = useTheme();
  const media = window.matchMedia('(prefers-color-scheme: dark)');
  const preference = createThemePreference(localStorageOrNone(), media.matches);
  const theme = ref<ThemeName>(preference.current());

  function apply(): void {
    theme.value = preference.current();
    vuetifyTheme.change(theme.value);
    document.documentElement.style.colorScheme = theme.value;
  }

  const onSystemChange = (): void => {
    preference.setSystem(media.matches);
    apply();
  };
  media.addEventListener('change', onSystemChange);
  onScopeDispose(() => media.removeEventListener('change', onSystemChange));

  watch(
    [() => session.baseUrl, () => session.catalog?.adapterInstanceId ?? null],
    ([deployment, adapter]) => {
      if (deployment !== null) {
        preference.setScope({ deployment, adapter });
      }
      apply();
    },
    { immediate: true },
  );

  function toggle(): void {
    preference.toggle();
    apply();
  }

  return { theme, toggle };
}
