// What the user selected, and how it is remembered. Preferences are scoped by deployment, adapter and source and
// revalidated against the catalog (simulation.md "Composition rules" 6).
import type { CatalogManifest, ReportDescriptor, ReportKey, SignalDescriptor, StreamKey } from '@moav/client';
import { findSignal, isNumericSignal, requiresEntity } from '../../catalog';

export const MAX_SIGNAL_STREAMS = 20;
/** The gateway accepts 50 report streams per connection; a few are enough to inspect payloads. */
export const MAX_REPORT_STREAMS = 10;

export type Selected =
  | { readonly kind: 'signal'; readonly id: string; readonly shape: string; readonly key: StreamKey }
  | { readonly kind: 'report'; readonly id: string; readonly shape: string; readonly key: ReportKey };

export function signalSelectionId(key: StreamKey): string {
  return JSON.stringify(['signal', key.providerId, key.entityId ?? null, key.signalId]);
}

export function reportSelectionId(key: ReportKey): string {
  return JSON.stringify(['report', key.providerId, key.entityId ?? null, key.reportId]);
}

/** The parts of a descriptor that make earlier data incomparable when they change. */
function signalShape(signal: SignalDescriptor): string {
  return JSON.stringify([signal.valueType, signal.unit ?? null]);
}

function reportShape(report: ReportDescriptor): string {
  return JSON.stringify([report.schemaId, report.schemaVersion]);
}

function hasEntity(catalog: CatalogManifest, providerId: string, entityId: string): boolean {
  return catalog.entities.some((e) => e.providerId === providerId && e.id === entityId);
}

function entityMatches(catalog: CatalogManifest, providerId: string, entityId: string | undefined, scoped: boolean) {
  return scoped ? entityId !== undefined && hasEntity(catalog, providerId, entityId) : entityId === undefined;
}

/** The selection for a stream the catalog declares and that can be shown live, else `undefined`. */
export function selectSignalKey(catalog: CatalogManifest, key: StreamKey): Selected | undefined {
  const signal = findSignal(catalog, key.providerId, key.signalId);
  if (
    !signal ||
    !isNumericSignal(signal) ||
    !entityMatches(catalog, key.providerId, key.entityId, requiresEntity(catalog, signal))
  ) {
    return undefined;
  }
  return { kind: 'signal', id: signalSelectionId(key), shape: signalShape(signal), key };
}

export function selectReportKey(catalog: CatalogManifest, key: ReportKey): Selected | undefined {
  const report = catalog.reports.find((r) => r.providerId === key.providerId && r.id === key.reportId);
  if (!report || !entityMatches(catalog, key.providerId, key.entityId, report.entityScoped)) {
    return undefined;
  }
  return { kind: 'report', id: reportSelectionId(key), shape: reportShape(report), key };
}

/** The selection as the catalog declares it now, or `undefined` when it is gone or changed its type. */
export function revalidate(catalog: CatalogManifest, selected: Selected): Selected | undefined {
  const current =
    selected.kind === 'signal' ? selectSignalKey(catalog, selected.key) : selectReportKey(catalog, selected.key);
  return current?.shape === selected.shape ? current : undefined;
}

export function selectionLabel(selected: Selected): string {
  const { providerId, entityId } = selected.key;
  const id = selected.kind === 'signal' ? selected.key.signalId : selected.key.reportId;
  return [providerId, entityId, id].filter(Boolean).join('/');
}

export interface PreferenceStorage {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
}

export interface Scope {
  readonly deployment: string;
  readonly adapter: string;
}

function storageKey(scope: Scope): string {
  return `moav-demo:live:${JSON.stringify([scope.deployment, scope.adapter])}`;
}

interface Entry {
  readonly kind: 'signal' | 'report';
  readonly entityId?: string;
  readonly id: string;
  readonly shape: string;
  /** Position in the selection, across sources. */
  readonly order: number;
}

function isEntry(value: unknown): value is Entry {
  const e = value as Partial<Entry> | null;
  return (
    typeof e === 'object' &&
    e !== null &&
    (e.kind === 'signal' || e.kind === 'report') &&
    typeof e.id === 'string' &&
    typeof e.shape === 'string' &&
    typeof e.order === 'number' &&
    (e.entityId === undefined || typeof e.entityId === 'string')
  );
}

/** Stores the selections grouped by source. Blocked or missing storage is ignored. */
export function saveSelections(
  storage: PreferenceStorage | undefined,
  scope: Scope,
  selections: readonly Selected[],
): void {
  const sources: Record<string, Entry[]> = {};
  selections.forEach((selected, order) => {
    const { providerId, entityId } = selected.key;
    (sources[providerId] ??= []).push({
      kind: selected.kind,
      ...(entityId === undefined ? {} : { entityId }),
      id: selected.kind === 'signal' ? selected.key.signalId : selected.key.reportId,
      shape: selected.shape,
      order,
    });
  });
  try {
    storage?.setItem(storageKey(scope), JSON.stringify({ sources }));
  } catch {
    // Not persisted.
  }
}

/** The stored selections, not yet revalidated. Unreadable content counts as nothing stored. */
export function loadSelections(storage: PreferenceStorage | undefined, scope: Scope): Selected[] {
  let stored: unknown;
  try {
    stored = JSON.parse(storage?.getItem(storageKey(scope)) ?? 'null');
  } catch {
    return [];
  }
  const sources = (stored as { sources?: unknown } | null)?.sources;
  if (typeof sources !== 'object' || sources === null) {
    return [];
  }
  return Object.entries(sources)
    .flatMap(([providerId, entries]) =>
      (Array.isArray(entries) ? entries.filter(isEntry) : []).map((entry) => ({ providerId, entry })),
    )
    .sort((a, b) => a.entry.order - b.entry.order)
    .map(({ providerId, entry }): Selected => {
      const scoped = { providerId, ...(entry.entityId === undefined ? {} : { entityId: entry.entityId }) };
      if (entry.kind === 'signal') {
        const key = { ...scoped, signalId: entry.id };
        return { kind: 'signal', id: signalSelectionId(key), shape: entry.shape, key };
      }
      const key = { ...scoped, reportId: entry.id };
      return { kind: 'report', id: reportSelectionId(key), shape: entry.shape, key };
    });
}
