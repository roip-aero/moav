// Design tokens of the application: type, spacing, shape and the colours of both themes. Components use the Vuetify
// colour names or the CSS variables from `tokenCssVariables()`, never literal values.

export const typeScale = {
  readout: '2rem',
  heading: '1.875rem',
  title: '1.0625rem',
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

export const radii = { control: '6px', card: '10px' } as const;

/** What a status colour means. */
export type StatusTone = 'success' | 'warning' | 'error' | 'info' | 'neutral';

export const statusColors: Readonly<Record<'light' | 'dark', Readonly<Record<StatusTone, string>>>> = {
  light: { success: '#146C2E', warning: '#855000', error: '#B3261E', info: '#0A55C4', neutral: '#46575C' },
  dark: { success: '#7FDB9A', warning: '#FFCB57', error: '#FFB0A8', info: '#A3C9FF', neutral: '#B7C6C9' },
};

/** Identity of a charted stream, in fixed order. Never used for a status. */
export const seriesColors: Readonly<Record<'light' | 'dark', readonly string[]>> = {
  light: ['#257DE0', '#F47230', '#00B894', '#F2A600', '#EE7FAC', '#008A17', '#6A4CE2', '#EC4647'],
  dark: ['#338CED', '#E76624', '#00A888', '#D28E05', '#E24D8B', '#0AAC23', '#9887EF', '#EB6263'],
};

function seriesTheme(name: 'light' | 'dark'): Record<string, string> {
  return Object.fromEntries(seriesColors[name].map((color, i) => [`series-${i + 1}`, color]));
}

/** Status colours as they read on the dark frame, in both themes (`rail-success`, …). */
function railTheme(): Record<string, string> {
  return Object.fromEntries(
    Object.entries(statusColors.dark).flatMap(([tone, color]) => [
      [`rail-${tone}`, color],
      [`on-rail-${tone}`, '#08181F'],
    ]),
  );
}

/**
 * A cool instrument console: white panels on a blue-grey deck in petrol ink, framed by a dark bar and navigation in
 * both themes. Colour is kept for actions, states and data.
 */
export const themes = {
  light: {
    dark: false,
    colors: {
      background: '#E8EDF0',
      surface: '#FFFFFF',
      panel: '#F3F6F8',
      'surface-variant': '#3B5157',
      'on-background': '#10242C',
      'on-surface': '#10242C',
      primary: '#0A5C6E',
      'on-primary': '#FFFFFF',
      rail: '#0C222B',
      'on-rail': '#E3EEF0',
      'rail-accent': '#5FD0DF',
      ...railTheme(),
      ...statusColors.light,
      ...seriesTheme('light'),
    },
    variables: { 'border-color': '#10242C', 'border-opacity': 0.13, 'medium-emphasis-opacity': 0.76 },
  },
  dark: {
    dark: true,
    colors: {
      background: '#0A1419',
      surface: '#13222A',
      panel: '#182A33',
      'surface-variant': '#B9CDD1',
      'on-background': '#E0EBED',
      'on-surface': '#E0EBED',
      primary: '#6FCFDD',
      'on-primary': '#04222A',
      rail: '#061016',
      'on-rail': '#D8E7EA',
      'rail-accent': '#5FD0DF',
      ...railTheme(),
      ...statusColors.dark,
      ...seriesTheme('dark'),
    },
    variables: { 'border-color': '#C8E0E6', 'border-opacity': 0.15, 'medium-emphasis-opacity': 0.76 },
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
