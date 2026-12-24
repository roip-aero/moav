// Chooses streams and operations by what descriptors declare, never by their names.
import type {
  CatalogManifest,
  OperationDescriptor,
  ReportDescriptor,
  ReportKey,
  SignalDescriptor,
  StreamKey,
} from '@moav/client';

export interface StreamSelection {
  readonly report: ReportDescriptor;
  readonly signals: readonly SignalDescriptor[];
  readonly entityIds: readonly (string | null)[];
}

const NUMERIC = new Set(['int32', 'uint32', 'int64', 'uint64', 'float32', 'float64', 'decimal']);

/** The report that owns the first numeric signal, with all of its signals. */
export function selectStreams(catalog: CatalogManifest, maxEntities: number): StreamSelection {
  const numeric = catalog.signals.find((signal) => NUMERIC.has(signal.valueType));
  if (!numeric) throw new Error('The catalog declares no numeric signal.');
  const report = catalog.reports.find((r) => r.providerId === numeric.providerId && r.id === numeric.reportId);
  if (!report) throw new Error('The numeric signal has no report.');
  const entityIds = report.entityScoped
    ? catalog.entities
        .filter((entity) => entity.providerId === report.providerId)
        .slice(0, maxEntities)
        .map((entity) => entity.id)
    : [null];
  if (!entityIds.length) throw new Error('The selected report needs an entity and the source declares none.');
  const signals = catalog.signals.filter((s) => s.providerId === report.providerId && s.reportId === report.id);
  return { report, signals, entityIds };
}

export function signalStreams({ report, signals, entityIds }: StreamSelection): StreamKey[] {
  return entityIds.flatMap((entityId) =>
    signals.map((signal) => ({
      providerId: report.providerId,
      ...(entityId ? { entityId } : {}),
      signalId: signal.id,
    })),
  );
}

export function reportStreams({ report, entityIds }: StreamSelection): ReportKey[] {
  return entityIds.map((entityId) => ({
    providerId: report.providerId,
    ...(entityId ? { entityId } : {}),
    reportId: report.id,
  }));
}

/** The first operation of the source with the capability, and the entity to address when one is required. */
export function selectOperation(
  catalog: CatalogManifest,
  operations: readonly OperationDescriptor[],
  providerId: string,
  capability: string,
): { operation: OperationDescriptor; entityId: string | null } {
  const operation = operations.find((o) => o.providerId === providerId && o.capabilities.includes(capability));
  if (!operation) throw new Error(`The source offers no operation with capability '${capability}'.`);
  if (operation.target.requirement !== 'required') return { operation, entityId: null };
  const allowed = operation.target.entityTypes;
  const entity = catalog.entities.find(
    (e) =>
      e.providerId === providerId && (allowed.length === 0 || (e.entityType != null && allowed.includes(e.entityType))),
  );
  if (!entity) throw new Error(`No entity can be targeted by the '${capability}' operation.`);
  return { operation, entityId: entity.id };
}
