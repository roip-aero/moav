import { isLosslessNumber } from '@moav/client';
import type { CatalogManifest, OperationDescriptor, OriginHealth } from '@moav/client';
import type { StatusTone } from '../../tokens';

export type SourceStateKind =
  'active' | 'paused' | 'silent' | 'interrupted' | 'degraded' | 'unavailable' | 'faulted' | 'unknown';

export interface SourceState {
  readonly kind: SourceStateKind;
  readonly label: string;
  readonly health: 'healthy' | 'degraded' | 'unavailable' | 'unknown';
  readonly tone: StatusTone;
}

const STATES: Readonly<Record<SourceStateKind, SourceState>> = {
  active: { kind: 'active', label: 'Active', health: 'healthy', tone: 'success' },
  paused: { kind: 'paused', label: 'Paused (intentional)', health: 'healthy', tone: 'info' },
  silent: { kind: 'silent', label: 'Silent (unexpected)', health: 'degraded', tone: 'warning' },
  interrupted: { kind: 'interrupted', label: 'Interrupted', health: 'unavailable', tone: 'error' },
  degraded: { kind: 'degraded', label: 'Degraded', health: 'degraded', tone: 'warning' },
  unavailable: { kind: 'unavailable', label: 'Unavailable', health: 'unavailable', tone: 'error' },
  faulted: { kind: 'faulted', label: 'Faulted', health: 'unavailable', tone: 'error' },
  unknown: { kind: 'unknown', label: 'Unknown', health: 'unknown', tone: 'neutral' },
};

/** Connectivity first: a source that is not connected is never shown as merely paused or silent. */
export function sourceState(health: OriginHealth | undefined): SourceState {
  if (!health) {
    return STATES.unknown;
  }
  switch (health.connectivity) {
    case 'connected':
      break;
    case 'reconnecting':
      return STATES.interrupted;
    case 'degraded':
      return STATES.degraded;
    case 'faulted':
      return STATES.faulted;
    default:
      return STATES.unavailable;
  }
  switch (health.activity) {
    case 'active':
    case 'paused':
    case 'silent':
    case 'degraded':
    case 'unavailable':
      return STATES[health.activity];
    default:
      return STATES.unknown;
  }
}

/** The newer of the pushed (`subscribeHealth`) and polled (`getProviderStatus`) states; the pushed one on a tie. */
export function latestHealth(
  pushed: OriginHealth | undefined,
  polled: OriginHealth | undefined,
): OriginHealth | undefined {
  if (!pushed || !polled) {
    return pushed ?? polled;
  }
  return Date.parse(polled.changedAt) > Date.parse(pushed.changedAt) ? polled : pushed;
}

/** Names the affected sources only; `null` when none is. An intentional pause does not degrade a source. */
export function degradedMessage(
  sources: readonly { readonly name: string; readonly state: SourceState }[],
): string | null {
  const affected = sources.filter((s) => s.state.health === 'degraded' || s.state.health === 'unavailable');
  return affected.length
    ? `Degraded: ${affected.map((s) => `${s.name} (${s.state.label.toLowerCase()})`).join(', ')}`
    : null;
}

export const CONTROL_KINDS = ['pause', 'resume', 'step', 'reset', 'speed', 'scenario', 'sample', 'statistics'] as const;
export type ControlKind = (typeof CONTROL_KINDS)[number];

/** What the button of a control says. */
export const CONTROL_LABELS: Readonly<Record<ControlKind, string>> = {
  pause: 'Pause',
  resume: 'Resume',
  step: 'Step',
  reset: 'Reset',
  speed: 'Set speed',
  scenario: 'Run scenario',
  sample: 'Take sample',
  statistics: 'Read statistics',
};

export interface DeclaredControl {
  readonly kind: ControlKind;
  readonly operation: OperationDescriptor;
}

/** The controls a source offers: one per operation of it that declares a known `simulation.*` capability. */
export function simulationControls(catalog: CatalogManifest, providerId: string): DeclaredControl[] {
  const operations = (catalog.operations ?? []).filter((o) => o.providerId === providerId);
  return CONTROL_KINDS.flatMap((kind) =>
    operations.filter((o) => o.capabilities.includes(`simulation.${kind}`)).map((operation) => ({ kind, operation })),
  );
}

export interface Field {
  readonly name: string;
  readonly kind: 'integer' | 'number' | 'string' | 'boolean';
  readonly required: boolean;
  readonly minimum?: number;
  readonly maximum?: number;
  readonly choices?: readonly string[];
}

function record(value: unknown): Record<string, unknown> | undefined {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : undefined;
}

function bound(value: unknown): number | undefined {
  if (isLosslessNumber(value)) {
    return value.toNumber();
  }
  return typeof value === 'number' ? value : undefined;
}

/**
 * The editable members of an operation input schema (a flat object). `null` when the input cannot be edited
 * generically; optional members of unsupported types are left out.
 */
export function parseFields(schema: unknown): Field[] | null {
  const root = record(schema);
  if (root?.['type'] !== 'object') {
    return null;
  }
  const required = Array.isArray(root['required']) ? (root['required'] as unknown[]) : [];
  const fields: Field[] = [];
  for (const [name, value] of Object.entries(record(root['properties']) ?? {})) {
    const property = record(value);
    const type = property?.['type'];
    const isRequired = required.includes(name);
    if (type !== 'integer' && type !== 'number' && type !== 'string' && type !== 'boolean') {
      if (isRequired) return null;
      continue;
    }
    const minimum = bound(property?.['minimum']);
    const maximum = bound(property?.['maximum']);
    const choices = property?.['enum'];
    fields.push({
      name,
      kind: type,
      required: isRequired,
      ...(minimum !== undefined ? { minimum } : {}),
      ...(maximum !== undefined ? { maximum } : {}),
      ...(Array.isArray(choices) ? { choices: choices.filter((c): c is string => typeof c === 'string') } : {}),
    });
  }
  return fields;
}

export type FieldValues = Readonly<Record<string, string | boolean>>;

/** Starting form values. A choice is never preselected. */
export function defaultValues(fields: readonly Field[]): Record<string, string | boolean> {
  return Object.fromEntries(
    fields.map((field) => {
      if (field.kind === 'boolean') return [field.name, false];
      if (field.choices || field.kind === 'string') return [field.name, ''];
      const { minimum = -Infinity, maximum = Infinity } = field;
      const one = minimum <= 1 && maximum >= 1;
      return [field.name, String(field.kind === 'number' && one ? 1 : Number.isFinite(minimum) ? minimum : 1)];
    }),
  );
}

export type BuiltInput = { readonly input: Record<string, unknown> } | { readonly error: string };

/** The operation input under the schema's member names, or why the values cannot be sent. */
export function buildInput(fields: readonly Field[], values: FieldValues): BuiltInput {
  const input: Record<string, unknown> = {};
  for (const field of fields) {
    const value = values[field.name];
    if (field.kind === 'boolean') {
      input[field.name] = value === true;
      continue;
    }
    const text = String(value ?? '').trim();
    if (!text) {
      if (field.required) return { error: `${field.name} is required.` };
      continue;
    }
    if (field.kind === 'string') {
      input[field.name] = text;
      continue;
    }
    const number = Number(text);
    const { minimum = -Infinity, maximum = Infinity } = field;
    if (!Number.isFinite(number) || (field.kind === 'integer' && !Number.isInteger(number))) {
      return { error: `${field.name} must be ${field.kind === 'integer' ? 'a whole number' : 'a number'}.` };
    }
    if (number < minimum || number > maximum) {
      return { error: `${field.name} must be between ${minimum} and ${maximum}.` };
    }
    input[field.name] = number;
  }
  return { input };
}
