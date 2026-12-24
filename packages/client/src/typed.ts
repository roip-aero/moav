// Typed consumption (sdk.md): T is exposed only after the descriptor's schema identity and version are verified and the
// runtime payload passed validation.
import { MoavValidationError } from './errors.js';
import type { SchemaCheck } from './json-schema.js';
import type {
  CatalogManifest,
  LogicalValueType,
  ReportDescriptor,
  ReportKey,
  ReportObservation,
  SignalDescriptor,
  SignalObservation,
  StreamKey,
} from './types.js';

export interface TypedContract<T> {
  /** The report schema version this consumer was written for. */
  readonly schemaVersion: number;
  /** Optional expected schema identity. */
  readonly schemaId?: string | undefined;
  /** Runtime validator. It sees the exact payload, including any `LosslessNumber`. */
  readonly validate: (value: unknown) => value is T;
}

export interface TypedSignalContract<T> extends TypedContract<T> {
  /** The logical value type the consumer expects. No coercion happens. */
  readonly valueType: LogicalValueType;
}

export type SchemaMismatch = {
  readonly outcome: 'schemaMismatch';
  /** Absent when the value was recorded under a catalog revision whose schema cannot be determined. */
  readonly actualVersion?: number;
  readonly actualSchemaId?: string;
};

/** Outcome of a typed current-signal read. */
export type TypedSignalRead<T> =
  | { readonly outcome: 'value'; readonly value: T; readonly observation: SignalObservation }
  | { readonly outcome: 'null' | 'absent'; readonly observation: SignalObservation; readonly lastValid?: T }
  | { readonly outcome: 'unavailable' }
  | { readonly outcome: 'typeMismatch'; readonly actualType: LogicalValueType }
  | SchemaMismatch;

/** Outcome of a typed current-report read. */
export type TypedReportRead<T> =
  | { readonly outcome: 'value'; readonly value: T; readonly observation: ReportObservation }
  | { readonly outcome: 'unavailable' }
  | SchemaMismatch;

export type TypedSignalObservation<T> = Omit<SignalObservation, 'value'> & { readonly value?: T | null };
export type TypedReportObservation<T> = Omit<ReportObservation, 'data'> & { readonly data: T };

/** Verifies everything one typed subscription delivers. */
export interface SubscriptionGuard {
  /** Verifies the descriptors of `streams` in `manifest` and adopts it. */
  verify(manifest: CatalogManifest, streams: readonly (StreamKey | ReportKey)[]): void;
  /** Re-verifies another selection against the adopted manifest. */
  check(streams: readonly (StreamKey | ReportKey)[]): void;
  /** Throws `MoavValidationError` unless the observation may be exposed as typed. */
  accept(observation: SignalObservation | ReportObservation): void;
}

export function checked<T>(contract: TypedContract<T>, value: unknown, context: string): T {
  let ok: boolean;
  try {
    ok = contract.validate(value);
  } catch (error) {
    throw new MoavValidationError(context, '', 'the runtime validator threw', { cause: error });
  }
  if (!ok) throw new MoavValidationError(context, '', 'the runtime validator rejected the payload');
  return value as T;
}

export function checkedSignal<T>(contract: TypedSignalContract<T>, observation: SignalObservation): T {
  if (observation.validity !== 'valid' || observation.availability !== 'present')
    throw new MoavValidationError('typed signal', '', 'expected a present, valid measurement');
  return checked(contract, observation.value, 'typed signal');
}

export function assertSchema(check: SchemaCheck, value: unknown, context: string): void {
  let violation;
  try {
    violation = check(value);
  } catch (error) {
    throw new MoavValidationError(context, '', 'the schema could not be evaluated', { cause: error });
  }
  if (violation) {
    throw new MoavValidationError(context, violation.path, `violates the schema keyword '${violation.keyword}'`);
  }
}

export function reportDescriptor(
  manifest: CatalogManifest,
  providerId: string,
  reportId: string,
): ReportDescriptor | undefined {
  return manifest.reports.find((r) => r.providerId === providerId && r.id === reportId);
}

export function signalDescriptor(
  manifest: CatalogManifest,
  providerId: string,
  signalId: string,
): SignalDescriptor | undefined {
  return manifest.signals.find((s) => s.providerId === providerId && s.id === signalId);
}

export function matchesSchema(contract: TypedContract<unknown>, report: ReportDescriptor): boolean {
  return (
    report.schemaVersion === contract.schemaVersion &&
    (contract.schemaId === undefined || report.schemaId === contract.schemaId)
  );
}

export function signalGuard<T>(contract: TypedSignalContract<T>): SubscriptionGuard {
  const context = 'typed signal';
  let adopted: CatalogManifest | undefined;
  function inspect(manifest: CatalogManifest, streams: readonly (StreamKey | ReportKey)[]) {
    for (const key of streams) {
      const signalId = (key as StreamKey).signalId;
      const signal = signalDescriptor(manifest, key.providerId, signalId);
      const report = signal && reportDescriptor(manifest, key.providerId, signal.reportId);
      if (!signal || !report) throw new MoavValidationError(context, '', `'${signalId}' is not in the catalog`);
      if (signal.valueType !== contract.valueType) {
        throw new MoavValidationError(
          context,
          '',
          `'${signalId}' is ${signal.valueType}, not ${contract.valueType} (type mismatch)`,
        );
      }
      if (!matchesSchema(contract, report)) {
        throw new MoavValidationError(
          context,
          '',
          `'${signalId}' uses schema ${report.schemaId} version ${report.schemaVersion} (schema mismatch)`,
        );
      }
    }
  }
  return {
    verify(manifest, streams) {
      inspect(manifest, streams);
      adopted = manifest;
    },
    check(streams) {
      inspect(adopted as CatalogManifest, streams);
    },
    accept(observation) {
      const o = observation as SignalObservation;
      if (o.catalogRevision !== adopted?.revision) {
        throw new MoavValidationError(context, '', `catalog revision '${o.catalogRevision}' was not verified`);
      }
      if (o.availability === 'present') checkedSignal(contract, o);
    },
  };
}

export function reportGuard<T>(contract: TypedContract<T>, schemaId: string, check: SchemaCheck): SubscriptionGuard {
  const context = 'typed report';
  let adopted: CatalogManifest | undefined;
  function inspect(manifest: CatalogManifest, streams: readonly (StreamKey | ReportKey)[]) {
    for (const key of streams) {
      const reportId = (key as ReportKey).reportId;
      const report = reportDescriptor(manifest, key.providerId, reportId);
      if (!report) throw new MoavValidationError(context, '', `'${reportId}' is not in the catalog`);
      if (!matchesSchema(contract, report) || report.schemaId !== schemaId) {
        throw new MoavValidationError(
          context,
          '',
          `'${reportId}' uses schema ${report.schemaId} version ${report.schemaVersion} (schema mismatch)`,
        );
      }
    }
  }
  return {
    verify(manifest, streams) {
      inspect(manifest, streams);
      adopted = manifest;
    },
    check(streams) {
      inspect(adopted as CatalogManifest, streams);
    },
    accept(observation) {
      const o = observation as ReportObservation;
      if (o.catalogRevision !== adopted?.revision) {
        throw new MoavValidationError(context, '', `catalog revision '${o.catalogRevision}' was not verified`);
      }
      if (o.schemaVersion !== contract.schemaVersion) {
        throw new MoavValidationError(context, '', `observation has schema version ${o.schemaVersion}`);
      }
      assertSchema(check, o.data, context);
      checked(contract, o.data, context);
    },
  };
}
