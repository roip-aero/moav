import { describe, expect, it } from 'vitest';
import { createThemePreference, themeKey } from '../../src/theme';
import { healthTone, statusColors, themes, tokenCssVariables } from '../../src/tokens';

function memory() {
  const items = new Map<string, string>();
  return {
    items,
    getItem: (key: string) => items.get(key) ?? null,
    setItem: (key: string, value: string) => void items.set(key, value),
  };
}

const SCOPE = { deployment: 'http://one.test', adapter: 'adapter-1' };

describe('theme preference', () => {
  it('follows the system until the user overrides it', () => {
    const preference = createThemePreference(memory(), true);
    preference.setScope(SCOPE);
    expect(preference.current()).toBe('dark');
    preference.setSystem(false);
    expect(preference.current()).toBe('light');
    preference.toggle();
    preference.setSystem(false);
    expect(preference.current()).toBe('dark');
  });

  it('persists the override per deployment and adapter', () => {
    const storage = memory();
    const first = createThemePreference(storage, false);
    first.setScope(SCOPE);
    first.toggle();
    expect(storage.items.get(themeKey(SCOPE.deployment, SCOPE.adapter))).toBe('dark');

    const again = createThemePreference(storage, false);
    again.setScope(SCOPE);
    expect(again.current()).toBe('dark');
    again.setScope({ ...SCOPE, adapter: 'adapter-2' });
    expect(again.current()).toBe('light');
    again.setScope({ deployment: 'http://two.test', adapter: 'adapter-1' });
    expect(again.current()).toBe('light');
  });

  it('applies the override of the last adapter before the catalog has arrived', () => {
    const storage = memory();
    const first = createThemePreference(storage, false);
    first.setScope(SCOPE);
    first.toggle();
    const reload = createThemePreference(storage, false);
    reload.setScope({ deployment: SCOPE.deployment, adapter: null });
    expect(reload.current()).toBe('dark');
  });

  it('saves a choice made before the adapter was known', () => {
    const storage = memory();
    const preference = createThemePreference(storage, false);
    preference.setScope({ deployment: SCOPE.deployment, adapter: null });
    preference.toggle();
    preference.setScope(SCOPE);
    expect(preference.current()).toBe('dark');
    expect(storage.items.get(themeKey(SCOPE.deployment, SCOPE.adapter))).toBe('dark');
  });

  it('works without usable storage and ignores unknown stored values', () => {
    const broken = {
      getItem: () => {
        throw new Error('blocked');
      },
      setItem: () => {
        throw new Error('blocked');
      },
    };
    for (const storage of [broken, undefined]) {
      const preference = createThemePreference(storage, false);
      preference.setScope(SCOPE);
      preference.toggle();
      expect(preference.current()).toBe('dark');
    }
    const storage = memory();
    storage.setItem(themeKey(SCOPE.deployment, SCOPE.adapter), 'purple');
    const preference = createThemePreference(storage, false);
    preference.setScope(SCOPE);
    expect(preference.current()).toBe('light');
  });
});

/** WCAG 2 relative luminance of `#RRGGBB`. */
function luminance(color: string): number {
  const [r = 0, g = 0, b = 0] = [1, 3, 5].map((i) => {
    const channel = parseInt(color.slice(i, i + 2), 16) / 255;
    return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

describe('design tokens', () => {
  it.each(['light', 'dark'] as const)('keeps every status colour readable on the %s theme', (name) => {
    for (const color of Object.values(statusColors[name])) {
      for (const behind of [themes[name].colors.surface, themes[name].colors.background]) {
        const [high, low] = [luminance(color), luminance(behind)].sort((a, b) => b - a);
        expect(((high ?? 0) + 0.05) / ((low ?? 0) + 0.05), `${color} on ${behind}`).toBeGreaterThanOrEqual(4.5);
      }
    }
  });

  it('maps health statuses and exposes the scales as CSS variables', () => {
    expect(['healthy', 'degraded', 'unhealthy', 'other', undefined].map(healthTone)).toEqual([
      'success',
      'warning',
      'error',
      'neutral',
      'neutral',
    ]);
    expect(tokenCssVariables()).toMatchObject({ '--moav-space-md': '1rem', '--moav-text-body': '0.9375rem' });
  });
});
