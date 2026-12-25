// Design tokens of the application: type, spacing, shape and the colours of both themes. Components use the Vuetify
// colour names or the CSS variables from `tokenCssVariables()`, never literal values.

export const typeScale = {
  readout: '1.75rem',
  heading: '1.625rem',
  title: '1.125rem',
  body: '0.9375rem',
  caption: '0.8125rem',
} as const;

/**
 * Installed fonts only, so nothing is loaded at run time. Titles and readouts use the engineering lettering of
 * instrument panels (DIN 1451); text uses the system's reading face.
 */
export const fonts = {
  display: "Bahnschrift, 'DIN Alternate', 'DIN Next', 'Roboto Condensed', 'Arial Narrow', system-ui, sans-serif",
  text: "'Segoe UI Variable Text', 'Segoe UI', system-ui, -apple-system, 'Helvetica Neue', Arial, sans-serif",
  code: "'Cascadia Mono', 'SF Mono', Consolas, Menlo, 'Liberation Mono', monospace",
} as const;

export const spacing = {
  xs: '0.25rem',
  sm: '0.5rem',
  md: '1rem',
  lg: '1.5rem',
  xl: '2rem',
} as const;

export const radii = { control: '4px', card: '6px' } as const;

/** What a status colour means. */
export type StatusTone = 'success' | 'warning' | 'error' | 'info' | 'neutral';

export const statusColors: Readonly<Record<'light' | 'dark', Readonly<Record<StatusTone, string>>>> = {
  light: { success: '#1B5E20', warning: '#7A4200', error: '#A8231B', info: '#0B4FB8', neutral: '#46575C' },
  dark: { success: '#8AD0A0', warning: '#F5CF6B', error: '#F5B9B4', info: '#A9CBFA', neutral: '#B7C6C9' },
};

/** Identity of a charted stream, in fixed order. Never used for a status. */
export const seriesColors: Readonly<Record<'light' | 'dark', readonly string[]>> = {
  light: ['#257DE0', '#F47230', '#00B894', '#F2A600', '#EE7FAC', '#008A17', '#6A4CE2', '#EC4647'],
  dark: ['#338CED', '#E76624', '#00A888', '#D28E05', '#E24D8B', '#0AAC23', '#9887EF', '#EB6263'],
};

function seriesTheme(name: 'light' | 'dark'): Record<string, string> {
  return Object.fromEntries(seriesColors[name].map((color, i) => [`series-${i + 1}`, color]));
}

/** Drafting paper and petrol ink; the navigation is an instrument panel of the same ink in both themes. */
export const themes = {
  light: {
    dark: false,
    colors: {
      background: '#E9EFEE',
      surface: '#FBFCFC',
      'surface-variant': '#3B5157',
      'on-background': '#10292F',
      'on-surface': '#10292F',
      primary: '#0B5563',
      'on-primary': '#FFFFFF',
      rail: '#12363F',
      'on-rail': '#DDEBEC',
      ...statusColors.light,
      ...seriesTheme('light'),
    },
    variables: { 'border-color': '#10292F', 'border-opacity': 0.16, 'medium-emphasis-opacity': 0.76 },
  },
  dark: {
    dark: true,
    colors: {
      background: '#0E1C21',
      surface: '#16282E',
      'surface-variant': '#B9CDD1',
      'on-background': '#DCE8E9',
      'on-surface': '#DCE8E9',
      primary: '#7CCBD8',
      'on-primary': '#06262D',
      rail: '#0A2730',
      'on-rail': '#D3E5E7',
      ...statusColors.dark,
      ...seriesTheme('dark'),
    },
    variables: { 'border-color': '#DCE8E9', 'border-opacity': 0.16, 'medium-emphasis-opacity': 0.76 },
  },
};

/** Tone of a health status of the gateway (`healthy`, `degraded`, `unhealthy`; anything else is unknown). */
export function healthTone(status: string | undefined): StatusTone {
  switch (status) {
    case 'healthy':
      return 'success';
    case 'degraded':
      return 'warning';
    case 'unhealthy':
      return 'error';
    default:
      return 'neutral';
  }
}

/** Type, spacing and shape as CSS custom properties (`--moav-text-body`, `--moav-space-md`, …). */
export function tokenCssVariables(): Record<string, string> {
  const named = (prefix: string, values: Readonly<Record<string, string>>): [string, string][] =>
    Object.entries(values).map(([name, value]) => [`--moav-${prefix}-${name}`, value]);
  return Object.fromEntries([
    ...named('text', typeScale),
    ...named('font', fonts),
    ...named('space', spacing),
    ...named('radius', radii),
  ]);
}
