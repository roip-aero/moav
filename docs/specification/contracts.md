# Contracts, identity and ingestion

## Catalog

Expose a revisioned manifest containing API compatibility, active adapter instance, source providerIds and capabilities, entities, report and signal descriptors, operation descriptors and immutable schema references. Store the revision used at validation with each observation and accepted request. A deployment changes catalog only on restart. Clients cache by deployment and revision, recheck on reconnect, and can fetch historical revisions.

Resource IDs are immutable, case-sensitive lowercase namespaced strings, up to 256 characters. Use lowercase letters, digits, dots and hyphens. Never reuse an ID for another meaning. Display names, descriptions, category paths, tags, precision, expected ranges and field paths may change. A new unit, incompatible type, measurement meaning or incompatible enum semantics requires a new signal ID. Validate against persisted revisions where available. Compatible revisions share history.

A stream key is (providerId, entityId or absent, signalId or reportId) within a deployment. Require an entity for entity-scoped reports. Scope caches to the deployment and catalog. A report owns zero or more explicitly declared signals. Each signal has exactly one owning report. Map fields by JSON Pointer using valuePath and optional timestampPath. No automatic extraction of undeclared fields. Support complete array signals and explicitly declared fixed indices. Variable arrays stay structured.

Example descriptor and corresponding occurrence, with illustrative invented identities:

```json
{
  "providerId": "demo.uav-b",
  "id": "b.review-score",
  "reportId": "b.inspection",
  "valuePath": "/summary/score",
  "valueType": "int32",
  "unit": "count",
  "categoryPath": ["Inspection"],
  "tags": ["sample"],
  "expectedIntervalMs": 1000,
  "staleAfterMs": 5000
}
```

```json
{
  "providerId": "demo.uav-b",
  "entityId": "unit-b",
  "reportId": "b.inspection",
  "catalogRevision": "demo-r1",
  "schemaVersion": 1,
  "sourceSessionId": "run-7",
  "observationId": "sample-42",
  "gatewaySessionId": "gw-8",
  "ingestionSequence": "183",
  "observationRef": "occ-183",
  "sourceTimestamp": "2026-01-01T10:00:00.1000000Z",
  "receivedTimestamp": "2026-01-01T10:00:00.1030000Z",
  "data": {"summary":{"score":7},"labels":[],"samples":[2,3]}
}
```

## Value semantics

Use JSON Schema for dynamic report structures and operation inputs and outputs. Baseline dialect proposed for implementation is Draft 2020-12 with an explicitly tested cross-language subset. Resolve only catalog-local references, bound nesting and complexity, and reject unsupported keywords affecting validation. Prepare validators and extraction paths at startup. Verify path cardinality, types, optionality, enum sets and nullability. Schema constraints reject invalid inputs. Expected ranges only flag unusual values.

| Logical type | Wire representation |
| --- | --- |
| Boolean, string, symbolic enum | Corresponding JSON primitive |
| Int32, UInt32, finite Float32 and Float64 | Range-checked JSON number |
| Int64, UInt64, exact decimal | Invariant decimal string, checked for range and precision |
| Timestamp | ISO 8601 UTC string preserving fractional precision |
| Array, object | Schema-validated JSON structure |
| Explicit null | JSON null only where permitted |
| Absent | Missing property, distinct from zero, false and null |

Reject non-finite numbers from typed delivery. SDKs retain exact timestamps and precision-sensitive values without lossy Date or Number conversion. Separate API major/minor, catalog revision and integer schema version. Additive optional envelope properties are compatible. Reject incompatible majors and unknown required capabilities.

## Processing order

1. Admit immutable IncomingReport with origin, optional entity, schema, optional source session, source ID and timestamp. Snapshot payload lifetime. Gateway stamps receipt UTC, unique occurrence reference and per-runtime monotonic ingestion sequence. Never trust these fields from providers.
2. Consume a bounded channel with one ordered processor initially. Resolve the prepared plan. Validate a complete snapshot atomically. Invalid reports update neither state nor normal history. Retain bounded diagnostic context and metrics. Preserve permitted optional absences without inheriting fields.
3. Extract declared signal observations with parent observationRef and signal ID. Prefer a declared per-signal timestamp when present, otherwise report time. Preserve source and receipt independently. Mark missing source time. Use effective time for current ordering, with ingestion order breaking ties within a runtime. Compare restored ties using durable order before newly admitted occurrences. Flag earlier times as out of order. Do not compare clocks across origins.
4. Identify repeats within a bounded configurable window by origin, source session, entity, report and nonempty provider observation ID. Identical values alone never imply duplication. An identity conflict with changed content raises a diagnostic. Store each accepted occurrence distinctly. Duplicates cannot refresh current state.
5. Update eligible report and signal state separately. A newer explicit null makes the measurement unavailable while retaining the last valid value. Missing optional fields preserve last-known timestamps and mark absence in the latest snapshot. A late report cannot roll back newer state. Publish coherent snapshots at an ingestion boundary.
6. Offer independent bounded batches to persistence and subscription routing. Keep live operation available on historical failure. Instrument every queue's depth, waits, overflow and shutdown. Slow cooperative producers. For uncontrollable inputs discard oldest queued items on saturation, count loss, record available gap evidence and degrade health. Never silently discard observations.

## Quality and restoration

Separate validity (valid, invalid, unknown), flags (duplicate, out of order, outside expected range, source time unavailable), availability (present, null, absent) and freshness (fresh, stale, never received, unknown). Compute freshness from elapsed receipt time of the last eligible measurement and descriptor threshold, including across pauses. Without a threshold report unknown once observed. Expose restored provenance separately. Preserve the most recent arrival for diagnostics.

Restore compatible persisted state per source and entity on startup, preserving original timestamps. Start a new gateway session. On a new synthetic session the prior session is historical context until replaced. Bound state by admitted streams and catalog entities. Account for evicted identity windows and unknown loss honestly.
