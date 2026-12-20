# Gateway API v1

Proposed transport contract. Publish OpenAPI for REST, versioned machine-readable hub envelopes, JSON Schema for dynamic payloads and shared examples. Return resources directly. Collections expose items, nextCursor, hasMore and relevant revision or snapshot metadata. Use ProblemDetails with stable code, status, title, detail, traceId, applicable correlationId and field errors. Never expose stack traces.

## REST under /api/v1

| Method | Path | Behavior |
| --- | --- | --- |
| GET | /system/info, /system/capabilities | Gateway and API versions, session, adapter, sources, revision, supported features and limits |
| GET | /system/provider, /system/health, /system/diagnostics | Source connectivity and activity, component health, counters and bounded operational evidence |
| GET | /catalog, /catalog/revisions/{revision} | Manifest or complete snapshot via view=full, revision ETags and compression |
| GET | /reports, /signals, /entities, /operations | Paged searchable descriptors with source filtering |
| GET | /reports/{id}, /signals/{id}, /entities/{id}, /operations/{id} | Individual descriptors. Require providerId for local entity IDs |
| GET | /schemas/{schemaId}/versions/{version} | Retrieve immutable schema, optionally scoped by catalog revision |
| POST | /current/signals/query, /current/reports/query | Read-only explicit stream lists including unavailable or restored state |
| POST | /history/signals/query, /history/reports/query | Read-only [time and quality queries](history.md) including coverage |
| GET | /history/reports/{observationRef}, /history/availability | Parent lookup or available ranges. Distinguish pending, expired and unknown |
| POST | /history/recovery/query, /history/export | Checkpoint-based recovery and streaming export |
| POST | /requests, /requests/{requestId}/cancel | [Durable submission and cooperative cancellation](requests.md) |
| GET | /requests, /requests/{requestId}, /requests/{requestId}/events | Filtered history, authoritative detail and lifecycle events |

Unversioned /health/live and /health/ready are process probes. REST works without a hub. Example history body follows.

```json
{
  "streams": [
    {"providerId":"demo.uav-a","entityId":"unit-a","signalId":"a.level"},
    {"providerId":"demo.uav-b","entityId":"unit-b","signalId":"b.review-score"},
    {"providerId":"demo.station","entityId":"desk-1","signalId":"station.depth"}
  ],
  "from":"2026-01-01T10:00:00Z",
  "to":"2026-01-01T10:15:00Z",
  "timeBasis":"source",
  "mode":"raw",
  "qualityPolicy":"allObservations",
  "includePrevious":true
}
```

## SignalR /hubs/v1/communication

One JSON connection per client. Thin hub dispatches to application services. SubscribeSignals, SubscribeReports, UpdateSignalSubscription, UpdateReportSubscription and Unsubscribe use connection-scoped client-generated IDs. Use explicit validated stream lists. SDK resolves categories and tags. Never accept executable filters. SubscribeRequests filters by request IDs, correlation IDs or all. SubscribeHealth receives component transitions. Unsubscribe releases registrations.

Subscription body includes subscriptionId, streams, delivery mode and interval, quality policy and includeSnapshot. Reject invalid selections atomically with individual reasons. Update by full replacement. Keep prior settings on rejection. Increment revision on success and snapshot newly added streams when requested. Acknowledgements identify gateway session, connection generation, subscription, revision and effective policy.

| Delivery | Meaning |
| --- | --- |
| EveryObservation | Every eligible occurrence, including repeats under requested policy. Report default |
| OnChange | Value, availability or relevant quality transition |
| Latest | Coalesced eligible current state, signal default every 100 ms |

Emit Snapshot, SnapshotComplete, SignalBatch, ReportBatch, DeliveryGap, RequestChanged and HealthChanged events. Data batches carry gatewaySessionId, generation, subscriptionId, subscriptionRevision, batchSequence and observations. Discard obsolete revisions. Track batch discontinuities per generation. Global ingestion sequence gaps alone do not prove subscriber loss.

```mermaid
sequenceDiagram
  participant C as SDK
  participant G as Gateway
  C->>G: Subscribe with snapshot
  G->>G: Register interest and capture state at boundary W
  G-->>C: Acknowledge generation and revision
  G-->>C: Snapshot chunks through W
  G-->>C: SnapshotComplete W
  G-->>C: Buffered eligible changes after W
  G-->>C: Live batches
```

Bound initialization buffers. Overflow produces a gap and reinitialization. Cap normal batching delay at 50 ms once eligible, count at 500 and serialized size at 256 KiB. Deliver an individually valid large report in a bounded single-item envelope with explicit overhead allowance. Test maximum payload sizes. Isolate outbound queues. Coalesce Latest, flag lost transitions or occurrences, disconnect sustained slow consumers and reconcile authoritative health and request state through REST.

## Recovery

After reconnect verify compatibility, session and revision. Refresh catalog if changed. Revalidate and restore each handle independently. Report removed streams explicitly. Default to snapshot. LiveOnly skips previous values. HistoricalBackfill is opt-in and duration-bounded. Buffer incoming live observations while scanning committed history, deduplicate overlaps, recheck persistence lag and expose recovered provenance. Signal incomplete recovery on expiry, loss, incompatible lineage or buffer overflow. Never promise exactly-once delivery.
