// Design tokens of the application: type scale, spacing and the colours of both themes. Components use the Vuetify
// colour names or the CSS variables from `tokenCssVariables()`, never literal values.

export const typeScale = {
  heading: '1.5rem',
  title: '1.25rem',
  body: '0.9375rem',
  caption: '0.8125rem',
} as const;

export const spacing = {
  xs: '0.25rem',
  sm: '0.5rem',
  md: '1rem',
  lg: '1.5rem',
  xl: '2rem',
} as const;

/** What a status colour means. */
export type StatusTone = 'success' | 'warning' | 'error' | 'info' | 'neutral';

export const statusColors: Readonly<Record<'light' | 'dark', Readonly<Record<StatusTone, string>>>> = {
  light: { success: '#1B5E20', warning: '#8A4B00', error: '#B3261E', info: '#0B57D0', neutral: '#5F6368' },
  dark: { success: '#81C995', warning: '#FDD663', error: '#F2B8B5', info: '#A8C7FA', neutral: '#BDC1C6' },
};

export const themes = {
  light: {
    dark: false,
    colors: { background: '#F6F7F9', surface: '#FFFFFF', primary: '#174EA6', ...statusColors.light },
  },
  dark: {
    dark: true,
    colors: { background: '#111315', surface: '#1B1E21', primary: '#A8C7FA', ...statusColors.dark },
  },
} as const;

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

/** The type scale and spacing as CSS custom properties (`--moav-text-body`, `--moav-space-md`, …). */
export function tokenCssVariables(): Record<string, string> {
  return Object.fromEntries([
    ...Object.entries(typeScale).map(([name, value]) => [`--moav-text-${name}`, value]),
    ...Object.entries(spacing).map(([name, value]) => [`--moav-space-${name}`, value]),
  ]);
}
