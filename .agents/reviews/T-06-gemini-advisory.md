APPROVED

Task T-06 implementation for M1 ingestion core has been reviewed against architectural rules, ADRs (`ADR-002`, `ADR-003`, `ADR-005`, `ADR-006`), specifications (`contracts.md`, `api.md`), and the specified acceptance criteria.

### Verification Summary
- **Catalog Validation & Preparation:** `CatalogCompiler`, `ReportSchema`, `SchemaComplexity`, and `SchemaPathChecker` correctly validate catalog structure, collisions, dangling references, JSON Pointer paths, schema complexity/recursion, and pattern matching before readiness, preparing extraction plans once at startup.
- **Gateway Trust Boundary:** `IngestionProcessor` and `AdmittedReport` ensure gateway stamps `receivedTimestamp`, `observationRef`, `gatewaySessionId`, and monotonic `ingestionSequence` at admission time; provider values for these are never trusted.
- **Atomic Rejection & Diagnostics:** Invalid reports (schema violations, invalid logical types, invalid timestamps, payload size/depth limits) are rejected atomically without mutating state or poisoning duplicate detection, recording bounded diagnostics.
- **Current State & Freshness:** `SignalStateCell` and `LiveState` maintain independent per-stream state, prevent rollback on out-of-order/late arrivals, preserve last valid values on explicit nulls, and compute freshness via `FakeTimeProvider`.
- **Bounded Channel & Backpressure:** `IngestionChannel` and `ReportPump` enforce explicit capacity and backpressure via cooperative waiting, exposing queue depth metrics.
- **Subscription Registry & Snapshot Boundary:** `LiveState.Subscribe` captures an atomic snapshot boundary $W$. Dedicated tests with concurrency hooks prove observations arriving during snapshot initialization are delivered exactly once without loss or duplication, and unsubscription/connection removal correctly releases registrations back to zero.
- **Clean Dependencies:** `Moav.Domain` and `Moav.Application` contain zero ASP.NET Core or SignalR references.
- **Test Coverage:** Comprehensive unit and integration test suites cover catalog compilation, path checking, ingestion processing, live subscriptions, backpressure, metrics, and determinism under fake time.

### Notes (non-blocking)
- Ensure that entry point projects utilizing catalog compilation set `<PreserveCompilationContext>true</PreserveCompilationContext>` as required for Roslyn runtime schema compilation via `Corvus.Json.Validator`.
