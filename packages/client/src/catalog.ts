// Searchable catalog resolution (api.md: the SDK resolves categories and tags into explicit stream lists).
import type { CatalogManifest, ReportDescriptor, ReportKey, SignalDescriptor, StreamKey } from './types.js';

/** Every given criterion must match. An empty selector matches the whole catalog. */
export interface StreamSelector {
  readonly providerId?: string | undefined;
  /** Keep only streams of this entity (entity-scoped reports). */
  readonly entityId?: string | undefined;
  /** Case-insensitive text in the ID, display name, description or a tag. */
  readonly search?: string | undefined;
  /** Prefix of the descriptor's category path. */
  readonly categoryPath?: readonly string[] | undefined;
  /** Tags the descriptor must all carry. */
  readonly tags?: readonly string[] | undefined;
}

type Descriptor = SignalDescriptor | ReportDescriptor;

function matches(d: Descriptor, selector: StreamSelector): boolean {
  const text = selector.search?.toLowerCase();
  return (
    (selector.providerId === undefined || d.providerId === selector.providerId) &&
    (selector.categoryPath ?? []).every((part, i) => d.categoryPath[i] === part) &&
    (selector.tags ?? []).every((tag) => d.tags.includes(tag)) &&
    (!text || [d.id, d.displayName, d.description ?? '', ...d.tags].some((v) => v.toLowerCase().includes(text)))
  );
}

/** The entities a report produces streams for; `undefined` is the single unscoped stream. */
function targets(catalog: CatalogManifest, report: ReportDescriptor, entityId: string | undefined) {
  if (!report.entityScoped) return entityId === undefined ? [undefined] : [];
  return catalog.entities
    .filter((e) => e.providerId === report.providerId && (entityId === undefined || e.id === entityId))
    .map((e) => e.id);
}

export function selectReports(catalog: CatalogManifest, selector: StreamSelector): ReportKey[] {
  return catalog.reports
    .filter((report) => matches(report, selector))
    .flatMap((report) =>
      targets(catalog, report, selector.entityId).map((entityId) => ({
        providerId: report.providerId,
        ...(entityId === undefined ? {} : { entityId }),
        reportId: report.id,
      })),
    );
}

export function selectSignals(catalog: CatalogManifest, selector: StreamSelector): StreamKey[] {
  return catalog.signals
    .filter((signal) => matches(signal, selector))
    .flatMap((signal) => {
      const report = catalog.reports.find((r) => r.providerId === signal.providerId && r.id === signal.reportId);
      if (!report) return [];
      return targets(catalog, report, selector.entityId).map((entityId) => ({
        providerId: signal.providerId,
        ...(entityId === undefined ? {} : { entityId }),
        signalId: signal.id,
      }));
    });
}
