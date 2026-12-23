import type { LosslessNumber } from './json.js';

// Hand-written wire types mirroring Moav.Contracts (camelCase JSON). Properties that the gateway omits when null are
// optional. 64-bit integers and timestamps stay strings so their exact representation is preserved.

/** A 64-bit integer encoded as an invariant decimal string, e.g. `"9007199254740993"`. Never convert it to `number`. */
export type Int64String = string;

/** An ISO 8601 UTC timestamp string as sent by the gateway, e.g. `"2026-01-01T10:00:00.0000000Z"`. */
export type TimestampString = string;

/** Logical value types of signal descriptors (contracts.md "Value semantics"). */
export type LogicalValueType =
  | 'boolean'
  | 'string'
  | 'enum'
  | 'int32'
  | 'uint32'
  | 'float32'
  | 'float64'
  | 'int64'
  | 'uint64'
  | 'decimal'
  | 'timestamp'
  | 'array'
  | 'object';

/** Whether an observation conformed to its schema. */
export type Validity = 'unknown' | 'valid' | 'invalid';

/** Presence of a measurement: a value, an explicit JSON null, or a missing optional property. */
export type Availability = 'present' | 'null' | 'absent';

/** Freshness computed by the gateway from receipt time and the descriptor threshold. */
export type Freshness = 'unknown' | 'fresh' | 'stale' | 'neverReceived';

/** Independent quality flags, serialized as an array of names. */
export type ObservationFlag = 'duplicate' | 'outOfOrder' | 'outsideExpectedRange' | 'sourceTimeUnavailable';

/** Subscription delivery modes. */
export type DeliveryMode = 'everyObservation' | 'onChange' | 'latest';

/** Which observations a subscription receives. */
export type QualityPolicy = 'allObservations' | 'excludeDuplicates' | 'validMeasurements';

/** Identity of a signal stream: provider, optional provider-local entity, and signal ID. Compared ordinally. */
export interface StreamKey {
  readonly providerId: string;
  readonly entityId?: string;
  readonly signalId: string;
}

export interface SourceDescriptor {
  readonly providerId: string;
  readonly displayName: string;
  readonly revision: string;
  readonly capabilities: readonly string[];
}

export interface EntityDescriptor {
  readonly providerId: string;
  readonly id: string;
  readonly displayName: string;
  readonly entityType?: string;
  readonly description?: string;
}

export interface ReportDescriptor {
  readonly providerId: string;
  readonly id: string;
  readonly displayName: string;
  readonly schemaId: string;
  readonly schemaVersion: number;
  readonly entityScoped: boolean;
  readonly expectedIntervalMs?: number;
  readonly categoryPath: readonly string[];
  readonly tags: readonly string[];
  readonly description?: string;
}

export interface ExpectedRange {
  readonly minimum?: number | LosslessNumber;
  readonly maximum?: number | LosslessNumber;
}

export interface SignalDescriptor {
  readonly providerId: string;
  readonly id: string;
  readonly reportId: string;
  readonly valuePath: string;
  readonly valueType: LogicalValueType;
  readonly displayName: string;
  readonly unit?: string;
  readonly timestampPath?: string;
  readonly enumValues?: readonly string[];
  readonly expectedRange?: ExpectedRange;
  readonly expectedIntervalMs?: number;
  readonly staleAfterMs?: number;
  readonly categoryPath: readonly string[];
  readonly tags: readonly string[];
  readonly description?: string;
}

export interface SchemaDescriptor {
  readonly schemaId: string;
  readonly version: number;
  /** JSON Schema document. */
  readonly schema: unknown;
}

/** Revisioned catalog snapshot returned by `GET /api/v1/catalog`. `schemas` is present only in the full view. */
export interface CatalogManifest {
  readonly apiVersion: string;
  readonly revision: string;
  readonly adapterInstanceId: string;
  readonly sources: readonly SourceDescriptor[];
  readonly entities: readonly EntityDescriptor[];
  readonly reports: readonly ReportDescriptor[];
  readonly signals: readonly SignalDescriptor[];
  readonly schemas?: readonly SchemaDescriptor[];
}

/** One admitted report occurrence. */
export interface ReportObservation {
  readonly providerId: string;
  readonly entityId?: string;
  readonly reportId: string;
  readonly catalogRevision: string;
  readonly schemaVersion: number;
  readonly sourceSessionId?: string;
  readonly observationId?: string;
  readonly gatewaySessionId: string;
  readonly ingestionSequence: Int64String;
  readonly observationRef: string;
  readonly sourceTimestamp?: TimestampString;
  readonly receivedTimestamp: TimestampString;
  readonly data: unknown;
  readonly validity: Validity;
  readonly flags: readonly ObservationFlag[];
}

/**
 * One measurement extracted from a report occurrence. `value` is present on the wire for `availability: "present"`
 * (any JSON value) and `"null"` (`value: null`); it is omitted for `"absent"`. Use the presence helpers
 * (`valuePresence`, `hasValueKey`) instead of comparing `value` with `undefined`. A JSON number that a double cannot
 * represent exactly (e.g. `9007199254740993`) arrives as a `LosslessNumber` holding the exact text, also when nested.
 */
export interface SignalObservation {
  readonly providerId: string;
  readonly entityId?: string;
  readonly signalId: string;
  readonly reportId: string;
  readonly observationRef: string;
  readonly catalogRevision: string;
  readonly gatewaySessionId: string;
  readonly ingestionSequence: Int64String;
  readonly sourceTimestamp?: TimestampString;
  readonly receivedTimestamp: TimestampString;
  readonly effectiveTimestamp: TimestampString;
  readonly value?: unknown;
  readonly availability: Availability;
  readonly validity: Validity;
  readonly flags: readonly ObservationFlag[];
}

/** Current state of one signal stream. `latest`/`lastValid` are omitted when never received. */
export interface CurrentSignalState {
  readonly providerId: string;
  readonly entityId?: string;
  readonly signalId: string;
  readonly latest?: SignalObservation;
  readonly lastValid?: SignalObservation;
  readonly freshness: Freshness;
  readonly evaluatedAt: TimestampString;
}

export interface CurrentSignalsResult {
  readonly gatewaySessionId: string;
  readonly catalogRevision: string;
  readonly items: readonly CurrentSignalState[];
}

/** A page of a searchable collection. `nextCursor` is opaque. */
export interface Page<T> {
  readonly items: readonly T[];
  readonly nextCursor?: string;
  readonly hasMore: boolean;
  readonly revision?: string;
}

export interface GatewayLimits {
  readonly maxSignalStreamsPerConnection: number;
  readonly maxBatchItems: number;
  readonly maxBatchDelayMs: number;
  readonly maxIncomingReportBytes: number;
}

/** Response of `GET /api/v1/system/info`. */
export interface SystemInfo {
  readonly gatewayVersion: string;
  readonly apiVersion: string;
  readonly gatewaySessionId: string;
  readonly adapterInstanceId?: string;
  readonly providerIds: readonly string[];
  readonly catalogRevision?: string;
  readonly features: readonly string[];
  readonly limits: GatewayLimits;
}

/** Body of the `SubscribeSignals` hub invocation. */
export interface SubscribeSignalsRequest {
  readonly subscriptionId: string;
  readonly streams: readonly StreamKey[];
  readonly delivery?: DeliveryMode;
  readonly intervalMs?: number;
  readonly qualityPolicy?: QualityPolicy;
  readonly includeSnapshot: boolean;
}

/** Reason one stream of a request was rejected. */
export interface StreamRejection {
  readonly stream: StreamKey;
  readonly code: string;
  readonly detail: string;
}

/** Effective delivery policy after gateway limits and defaults. */
export interface EffectiveDelivery {
  readonly delivery: DeliveryMode;
  readonly intervalMs?: number;
  readonly qualityPolicy: QualityPolicy;
  readonly includeSnapshot: boolean;
}

/** Acknowledgement of a subscribe request. */
export interface SubscriptionAck {
  readonly gatewaySessionId: string;
  readonly generation: Int64String;
  readonly subscriptionId: string;
  readonly revision: number;
  readonly accepted: boolean;
  readonly effective?: EffectiveDelivery;
  readonly rejections: readonly StreamRejection[];
}

/** `Snapshot` hub event: a chunk of current state captured at the snapshot boundary. */
export interface SnapshotChunk {
  readonly gatewaySessionId: string;
  readonly generation: Int64String;
  readonly subscriptionId: string;
  readonly subscriptionRevision: number;
  readonly boundarySequence: Int64String;
  readonly states: readonly CurrentSignalState[];
}

/** `SnapshotComplete` hub event. */
export interface SnapshotComplete {
  readonly gatewaySessionId: string;
  readonly generation: Int64String;
  readonly subscriptionId: string;
  readonly subscriptionRevision: number;
  readonly boundarySequence: Int64String;
}

/** `SignalBatch` hub event. `batchSequence` increases by one per batch within a generation. */
export interface SignalBatch {
  readonly gatewaySessionId: string;
  readonly generation: Int64String;
  readonly subscriptionId: string;
  readonly subscriptionRevision: number;
  readonly batchSequence: Int64String;
  readonly observations: readonly SignalObservation[];
}

/**
 * `DeliveryGap` hub event: observations of a subscription were lost (e.g. reason `queueOverflow`). No batch covers them.
 * When `closed` is true the gateway has closed the subscription and the caller must subscribe again.
 */
export interface DeliveryGap {
  readonly gatewaySessionId: string;
  readonly generation: Int64String;
  readonly subscriptionId: string;
  readonly subscriptionRevision: number;
  /** Last batch sequence delivered before the gap (`"0"` when none). */
  readonly afterBatchSequence: Int64String;
  /** Number of observations known to be lost. */
  readonly lost: Int64String;
  readonly reason: string;
  readonly closed: boolean;
}

/** RFC 9457 problem details with Moav extensions. */
export interface ProblemDetails {
  readonly type?: string;
  readonly title?: string;
  readonly status?: number;
  readonly detail?: string;
  readonly instance?: string;
  readonly code?: string;
  readonly traceId?: string;
  readonly correlationId?: string;
  readonly errors?: unknown;
  readonly [extension: string]: unknown;
}
