import type { Availability, ObservationFlag, SignalObservation, StreamKey } from './types.js';

/** The value of an observation as a discriminated union that keeps explicit null and absence apart. */
export type ObservationValue =
  | { readonly kind: 'present'; readonly value: unknown }
  | { readonly kind: 'null'; readonly value: null }
  | { readonly kind: 'absent' };

/** True when the wire object carries a `value` key (possibly `null`). Equivalent to `'value' in observation`. */
export function hasValueKey(
  observation: SignalObservation,
): observation is SignalObservation & { readonly value: unknown } {
  return Object.prototype.hasOwnProperty.call(observation, 'value');
}

/** True for an explicit JSON `"value": null`. */
export function isExplicitNull(observation: SignalObservation): boolean {
  return hasValueKey(observation) && observation.value === null;
}

/** True when the `value` key is missing entirely (the source omitted an optional property). */
export function isAbsent(observation: SignalObservation): boolean {
  return !hasValueKey(observation);
}

/** Presence derived from the wire representation alone (`value` key and its content), independent of `availability`. */
export function valuePresence(observation: SignalObservation): Availability {
  if (!hasValueKey(observation)) {
    return 'absent';
  }
  return observation.value === null ? 'null' : 'present';
}

/** Checked accessor: the value as a discriminated union. */
export function observationValue(observation: SignalObservation): ObservationValue {
  if (!hasValueKey(observation)) {
    return { kind: 'absent' };
  }
  return observation.value === null ? { kind: 'null', value: null } : { kind: 'present', value: observation.value };
}

/** Checked accessor: the value when it is a finite JSON number, else undefined. */
export function numberValue(observation: SignalObservation): number | undefined {
  const value: unknown = hasValueKey(observation) ? observation.value : undefined;
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

/** Checked accessor: the value when it is a JSON string (enum, string, int64, decimal or timestamp types). */
export function stringValue(observation: SignalObservation): string | undefined {
  const value: unknown = hasValueKey(observation) ? observation.value : undefined;
  return typeof value === 'string' ? value : undefined;
}

/** Checked accessor: the value when it is a JSON boolean. */
export function booleanValue(observation: SignalObservation): boolean | undefined {
  const value: unknown = hasValueKey(observation) ? observation.value : undefined;
  return typeof value === 'boolean' ? value : undefined;
}

export function hasFlag(observation: { readonly flags: readonly ObservationFlag[] }, flag: ObservationFlag): boolean {
  return observation.flags.includes(flag);
}

/** The signal stream key of an observation or current state. */
export function streamKeyOf(item: {
  readonly providerId: string;
  readonly entityId?: string;
  readonly signalId: string;
}): StreamKey {
  return item.entityId === undefined
    ? { providerId: item.providerId, signalId: item.signalId }
    : { providerId: item.providerId, entityId: item.entityId, signalId: item.signalId };
}

/** Canonical text form `provider/entity/signal` (or `provider/signal`), matching the gateway's StreamKey.ToString. */
export function streamKeyToString(key: StreamKey): string {
  return key.entityId === undefined
    ? `${key.providerId}/${key.signalId}`
    : `${key.providerId}/${key.entityId}/${key.signalId}`;
}

/** Ordinal, case-sensitive stream identity comparison. */
export function sameStream(a: StreamKey, b: StreamKey): boolean {
  return a.providerId === b.providerId && (a.entityId ?? null) === (b.entityId ?? null) && a.signalId === b.signalId;
}

/** API major version this SDK supports. */
export const SUPPORTED_API_MAJOR = 1;

/** Parses `major.minor`; undefined when malformed. */
export function parseApiVersion(apiVersion: string | undefined): { major: number; minor: number } | undefined {
  const match = /^(\d+)(?:\.(\d+))?$/.exec(apiVersion ?? '');
  if (!match) {
    return undefined;
  }
  return { major: Number(match[1]), minor: Number(match[2] ?? '0') };
}

/** True when a gateway advertising `apiVersion` is compatible with this SDK (same major). */
export function isCompatibleApiVersion(apiVersion: string | undefined): boolean {
  return parseApiVersion(apiVersion)?.major === SUPPORTED_API_MAJOR;
}
