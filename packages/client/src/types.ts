import type { components } from './generated/rest.js';

type Rest = components['schemas'];

export type LogicalValueType = Rest['LogicalValueType'];
export type Validity = Rest['Validity'];
export type Availability = Rest['Availability'];
export type Freshness = Rest['Freshness'];
export type StreamKey = Rest['StreamKey'];
export type SourceDescriptor = Rest['SourceDescriptor'];
export type EntityDescriptor = Rest['EntityDescriptor'];
export type ReportDescriptor = Rest['ReportDescriptor'];
export type ExpectedRange = Rest['ExpectedRange'];
export type SignalDescriptor = Rest['SignalDescriptor'];
export type SchemaDescriptor = Rest['SchemaDescriptor'];
export type CatalogManifest = Rest['CatalogManifest'];
export type SignalObservation = Rest['SignalObservation'];
export type CurrentSignalState = Rest['CurrentSignalState'];
export type CurrentSignalsQuery = Rest['CurrentSignalsQuery'];
export type CurrentSignalsResult = Rest['CurrentSignalsResult'];
export type GatewayLimits = Rest['GatewayLimits'];
export type SystemInfo = Rest['SystemInfo'];
export type SystemHealth = Rest['SystemHealth'];
export type ComponentHealth = Rest['ComponentHealth'];
export type OriginHealth = Rest['OriginHealth'];
export type ProviderStatus = Rest['ProviderStatus'];
export type SystemDiagnostics = Rest['SystemDiagnostics'];
export type GatewayCounters = Rest['GatewayCounters'];
export type OriginCounters = Rest['OriginCounters'];
/** The `HealthChanged` hub envelope: complete replacement state. */
export interface HealthChanged {
  readonly gatewaySessionId: string;
  readonly generation: Int64String;
  readonly subscriptionId: string;
  readonly health: SystemHealth;
}
export type ProblemDetails = Rest['ProblemDetails'] & { readonly correlationId?: string };
export type ObservationFlag = Rest['ObservationFlags'][number];
export type Int64String = SignalObservation['ingestionSequence'];
export type TimestampString = SignalObservation['receivedTimestamp'];

/** All descriptor pages share the same cursor and revision metadata. */
export type Page<T> = Omit<Rest['PageOfSignalDescriptor'], 'items'> & { readonly items: readonly T[] };

/** Subscription delivery modes. */
export type DeliveryMode = 'everyObservation' | 'onChange' | 'latest';

/** Which observations a subscription receives. */
export type QualityPolicy = 'allObservations' | 'excludeDuplicates' | 'validMeasurements';

/** One admitted report occurrence. */
export type ReportObservation = Rest['ReportObservation'];
export type ReportKey = Rest['ReportKey'];
export type CurrentReportState = ReportKey & { readonly latest?: ReportObservation };
export type ReportBatch = Omit<SignalBatch, 'observations'> & { readonly observations: readonly ReportObservation[] };
export type CurrentReportsQuery = Rest['CurrentReportsQuery'];
export type CurrentReportsResult = Rest['CurrentReportsResult'];
export type SignalHistoryQuery = Rest['HistoryQueryOfSignalKey'];
export type ReportHistoryQuery = Rest['HistoryQueryOfReportKey'];
export type SignalHistoryPage = Rest['HistoryResultOfSignalKeyAndSignalObservation'];
export type ReportHistoryPage = Rest['HistoryResultOfReportKeyAndReportObservation'];
export type HistoryPosition = Rest['HistoryPosition'];
export type HistoryAvailability = Rest['HistoryAvailability'];
export type HistoryOccurrence = Rest['HistoryOccurrence'];
export type HistoryParent = Rest['HistoryParent'];
export type RecoveryQuery = Rest['RecoveryQuery'];
export type RecoveryResult = Rest['RecoveryResult'];
export type ExportRequest = Rest['ExportRequest'];
export type ReceiptRange = Rest['ReceiptRange'];
export type NumericBucket = Rest['NumericBucket'];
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
  readonly stream: StreamKey | ReportKey;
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

/** Reconnect policy. Backfill starts after the supplied checkpoint or the committed position at subscription time. */
export type RecoveryPolicy =
  | 'snapshot'
  | 'liveOnly'
  | { readonly mode: 'historicalBackfill'; readonly durationMs: number; readonly after?: HistoryPosition };
/** Live sequence numbers belong to a registration. Recovered batches use sequence zero and carry a durable position. */
export interface SignalBatch {
  readonly recovered?: boolean;
  readonly position?: HistoryPosition;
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
