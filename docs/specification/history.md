# Historical storage and investigation

## Persistence contract

Define IHistoryWriter.WriteBatchAsync, IHistoryReader.QuerySignalsAsync and QueryReportsAsync, plus IHistoryMaintenance.ApplyRetentionAsync with cancellation. Expose query and result models only. Provide an in-memory test adapter and a Microsoft.Data.Sqlite adapter. No SQL, connections, ORM objects or IQueryable cross this boundary.

Start with compact relational rows, parameterized prepared statements, one serialized batch writer, separate read connections, WAL, timeouts and versioned migrations. A single transaction commits report payloads, all declared signal occurrences, original schema references and committed positions together. Preserve explicit nulls, absence information, flags, repeated values, duplicates and late arrivals. Invalid reports use bounded diagnostics. Keep catalog snapshots as long as referenced. Index stream plus source or receipt time and deterministic occurrence order. Reassess layout at M3.

| Logical records | Required keys and content |
| --- | --- |
| Catalog and schema revisions | Source, revision, descriptor and schema versions, immutable definitions |
| Report occurrences | Unique observationRef, source/session/entity, schema, both timestamps, gateway order, payload, quality |
| Signal occurrences | Parent reference and signal ID, typed value or availability, time and flags |
| Coverage and checkpoints | Storage lineage, committed order, covered intervals, known gaps, uncertainty |
| Diagnostics | Bounded reasons and correlation context without unrestricted payloads |

Maintain independent publication and persistence. A live parent reference may be pending. Expose committed position, lag and coverage. Retry transient errors with bounded backoff. On buffer exhaustion keep live delivery active, record losses when possible and mark uncertainty when evidence is unavailable.

## Queries

Query one or more explicit streams over UTC [from,to). Return separate series without automatic alignment. Source time is default and excludes missing source times. Received selects gateway time. Effective uses source then receipt and flags fallback. Disclose omissions where determinable. includePrevious returns the boundary observation separately and does not imply freshness.

Raw defaults to AllObservations. Also offer ExcludeDuplicates, ValidMeasurements (eligible non-null, no duplicates) and explicit flag filters. Reject unsupported filters. Preserve original identity and revision. Limit a page to 10,000 observations across series. Sort by chosen timestamp, durable order and stream ID. Bind opaque cursors to canonical query, storage lineage and first committed high-water mark. Exclude later commits, including late arrivals. Detect expiration and retention loss explicitly without holding a transaction across requests.

Numeric buckets return first, last, minimum and maximum with timestamps, observation-weighted average, total and valid counts and quality counts. Preserve precision rules. Filter before aggregating. Empty buckets stay empty. Provide state transitions for booleans and enums with original time and quality. Preserve string events and structured values. Never interpolate. Permit exact drill-down to a parent report even across compatible revisions.

## Coverage and recovery

Return complete, partial or unknown coverage for a declared scope, available interval, gap intervals with reasons, storage lineage and a committed position. Complete requires positive evidence of recorder continuity. Mark retention truncation or known overflow partial. Mark unprovable intervals unknown, including crash windows that lack reliable markers. A silent source can coexist with continuous recording. Report source activity separately. Express recording gaps in receipt time, even for source-time queries.

A storage position is an opaque committed boundary within a lineage. Keep positions stable across restarts and never reuse them after retention. Recovery reads strictly after a stored position up to a fixed committed boundary, in commit order. Advance only after processing complete occurrences. A BFF commits its local application records and checkpoint atomically. Deduplicate by parent reference and signal ID. A changed lineage or expired checkpoint requires explicit recovery failure and a new snapshot. A cursor paginates one query and cannot replace a checkpoint. No guarantee of lossless ingestion.

## Retention and export

Use receipt time, one hour rolling by default. Check every minute, remove oldest occurrences incrementally in batches initially capped at 10,000, and include WAL and reusable file space in accounting. Treat 10 GiB as a provisional disk budget. Apply earlier cleanup under pressure, surface the shortened interval and protect request storage. History can be disabled globally. No per-stream sampling or pinned intervals.

Stream CSV for scalar investigations and a ZIP with manifest.json, catalog.json, schemas/, reports.ndjson, signals.ndjson and optional diagnostics.ndjson. Describe selected sources, interval, clock, filters, schema revisions, coverage, related parent content and format version. Export only selected data and disclosed context. Bound memory, support cancellation, and report incomplete exports. Interactive replay remains deferred.
