/** Theme preference: the system setting until the user overrides it, remembered per deployment and adapter. */

export type ThemeName = 'light' | 'dark';

export interface PreferenceStorage {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
}

/** Where an override belongs. The adapter is unknown until a catalog has been seen. */
export interface ThemeScope {
  readonly deployment: string;
  readonly adapter: string | null;
}

export function themeKey(deployment: string, adapter: string): string {
  return `moav-demo:theme:${JSON.stringify([deployment, adapter])}`;
}

function adapterKey(deployment: string): string {
  return `moav-demo:adapter:${JSON.stringify(deployment)}`;
}

/**
 * Resolves the theme. `storage` may be missing or throw (private windows, blocked storage); the preference then lasts
 * only as long as the page.
 */
export function createThemePreference(storage: PreferenceStorage | undefined, systemDark: boolean) {
  let system: ThemeName = systemDark ? 'dark' : 'light';
  let override: ThemeName | null = null;
  /** Chosen before the adapter was known; written as soon as it is. */
  let unsaved = false;
  let deployment: string | null = null;
  let adapter: string | null = null;

  function read(key: string): string | null {
    try {
      return storage?.getItem(key) ?? null;
    } catch {
      return null;
    }
  }

  function write(key: string, value: string): void {
    try {
      storage?.setItem(key, value);
    } catch {
      // Not persisted.
    }
  }

  function save(): void {
    if (override && deployment !== null && adapter !== null) {
      write(themeKey(deployment, adapter), override);
      unsaved = false;
    }
  }

  return {
    current: (): ThemeName => override ?? system,
    setSystem(dark: boolean): void {
      system = dark ? 'dark' : 'light';
    },
    /** Loads the override of the scope. Without a known adapter, the one last seen on the deployment is assumed. */
    setScope(scope: ThemeScope): void {
      const next = scope.adapter ?? read(adapterKey(scope.deployment));
      if (scope.adapter !== null) {
        write(adapterKey(scope.deployment), scope.adapter);
      }
      if (scope.deployment === deployment && next === adapter) {
        return;
      }
      deployment = scope.deployment;
      adapter = next;
      if (unsaved) {
        save();
        return;
      }
      const stored = adapter === null ? null : read(themeKey(deployment, adapter));
      override = stored === 'light' || stored === 'dark' ? stored : null;
    },
    toggle(): void {
      override = (override ?? system) === 'dark' ? 'light' : 'dark';
      unsaved = true;
      save();
    },
  };
}
