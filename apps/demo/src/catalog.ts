import { sameStream } from '@moav/client';
import type { CatalogManifest, LogicalValueType, SignalDescriptor, StreamKey } from '@moav/client';

/**
 * Logical value types the application treats as numeric streams (contracts.md "Value semantics"). 64-bit integers and
 * `decimal` arrive as exact decimal strings and are displayed without conversion to `number`.
 */
export const NUMERIC_VALUE_TYPES: readonly LogicalValueType[] = [
  'int32',
  'uint32',
  'int64',
  'uint64',
  'float32',
  'float64',
  'decimal',
];

/** A select option: `title` is shown, `value` is the identifier. */
export interface Option {
  readonly title: string;
  readonly value: string;
}

/** What the user picked. `null` means "nothing selected". */
export interface Selection {
  readonly providerId: string | null;
  readonly entityId: string | null;
  readonly signalId: string | null;
}

export const EMPTY_SELECTION: Selection = { providerId: null, entityId: null, signalId: null };

export function isNumericSignal(signal: SignalDescriptor): boolean {
  return NUMERIC_VALUE_TYPES.includes(signal.valueType);
}

/** Label of a signal built from its descriptor: display name, plus the unit when the descriptor has one. */
export function signalLabel(signal: SignalDescriptor): string {
  return signal.unit ? `${signal.displayName} (${signal.unit})` : signal.displayName;
}

/** Sources declared by the catalog, plus any provider that only appears through its signals. */
export function sourceOptions(catalog: CatalogManifest): Option[] {
  const options: Option[] = catalog.sources.map((s) => ({ title: s.displayName || s.providerId, value: s.providerId }));
  const known = new Set(options.map((o) => o.value));
  for (const signal of catalog.signals) {
    if (!known.has(signal.providerId)) {
      known.add(signal.providerId);
      options.push({ title: signal.providerId, value: signal.providerId });
    }
  }
  return options;
}

export function entityOptions(catalog: CatalogManifest, providerId: string | null): Option[] {
  if (providerId === null) {
    return [];
  }
  return catalog.entities
    .filter((e) => e.providerId === providerId)
    .map((e) => ({ title: e.displayName || e.id, value: e.id }));
}

export function numericSignals(catalog: CatalogManifest, providerId: string | null): SignalDescriptor[] {
  return providerId === null ? [] : catalog.signals.filter((s) => s.providerId === providerId && isNumericSignal(s));
}

export function signalOptions(catalog: CatalogManifest, providerId: string | null): Option[] {
  return numericSignals(catalog, providerId).map((s) => ({ title: signalLabel(s), value: s.id }));
}

export function findSignal(catalog: CatalogManifest, providerId: string | null, signalId: string | null) {
  return catalog.signals.find((s) => s.providerId === providerId && s.id === signalId);
}

/**
 * Whether a signal's stream key needs an entity: true when its report is entity-scoped. A signal whose report is not
 * in the catalog is treated as entity-scoped when its provider declares entities.
 */
export function requiresEntity(catalog: CatalogManifest, signal: SignalDescriptor): boolean {
  const report = catalog.reports.find((r) => r.providerId === signal.providerId && r.id === signal.reportId);
  if (report) {
    return report.entityScoped;
  }
  return catalog.entities.some((e) => e.providerId === signal.providerId);
}

export interface ReconcileOptions {
  /** Fill an empty source or entity when it is the only option. Only for the first catalog load. */
  readonly autoSelect?: boolean;
}

/**
 * Drops selections the catalog no longer contains. When the selected stream is no longer valid (its source, its entity
 * for an entity-scoped signal, or the numeric signal itself is gone), the signal is cleared so the user has to pick
 * again; a replacement is never chosen for an existing selection. With `autoSelect` (first load only), an empty source
 * or entity is filled when it is the only option. A signal is never auto-selected.
 */
export function reconcileSelection(
  catalog: CatalogManifest,
  selection: Selection,
  options: ReconcileOptions = {},
): Selection {
  const autoSelect = options.autoSelect ?? false;
  const sources = sourceOptions(catalog);
  const providerLost = selection.providerId !== null && !sources.some((o) => o.value === selection.providerId);
  let providerId = providerLost ? null : selection.providerId;
  if (providerId === null && !providerLost && autoSelect && sources.length === 1) {
    providerId = sources[0]?.value ?? null;
  }

  const entities = entityOptions(catalog, providerId);
  const entityLost =
    selection.entityId !== null && (providerLost || !entities.some((o) => o.value === selection.entityId));
  let entityId = entityLost ? null : selection.entityId;
  if (entityId === null && !entityLost && autoSelect && entities.length === 1) {
    entityId = entities[0]?.value ?? null;
  }

  const signal = providerLost
    ? undefined
    : numericSignals(catalog, providerId).find((s) => s.id === selection.signalId);
  const signalId = signal && !(entityLost && requiresEntity(catalog, signal)) ? signal.id : null;
  return { providerId, entityId, signalId };
}

/** Whether `key` still names a numeric stream of the catalog. */
export function streamInCatalog(catalog: CatalogManifest, key: StreamKey): boolean {
  const resolved = resolveStream(catalog, {
    providerId: key.providerId,
    entityId: key.entityId ?? null,
    signalId: key.signalId,
  });
  return resolved !== undefined && sameStream(resolved, key);
}

/** Stream key of a complete selection, or `undefined` while something required is missing. */
export function resolveStream(catalog: CatalogManifest, selection: Selection): StreamKey | undefined {
  const signal = findSignal(catalog, selection.providerId, selection.signalId);
  if (!signal || !isNumericSignal(signal)) {
    return undefined;
  }
  if (!requiresEntity(catalog, signal)) {
    return { providerId: signal.providerId, signalId: signal.id };
  }
  if (
    selection.entityId === null ||
    !catalog.entities.some((e) => e.providerId === signal.providerId && e.id === selection.entityId)
  ) {
    return undefined;
  }
  return { providerId: signal.providerId, entityId: selection.entityId, signalId: signal.id };
}

/** Orders two decimal int64 strings (ingestion sequences) without losing precision. */
export function compareSequence(a: string, b: string): number {
  const x = BigInt(a);
  const y = BigInt(b);
  return x < y ? -1 : x > y ? 1 : 0;
}
