APPROVED

### Review Summary
- **BFF-01 (Host & Composition):** ASP.NET Core reference BFF cleanly hosted with singleton SDK clients per gateway, background connection maintenance, and graceful shutdown.
- **BFF-01 (Downstream Contracts & Transformation):** Exposes decoupled application-owned DTOs and enums without exposing internal SDK handles, storage paths, or provider types. Transformation correctly maps quality, units, source/received timestamps, and flags. Reflection test ensures strict isolation of downstream schemas.
- **BFF-01 (Live & Shared Subscriptions):** Verified via real Kestrel integration tests that multiple downstream SSE consumers share a single upstream registration, operate independently, and release subscriptions cleanly. Background collector runs independently of downstream sessions.
- **REC-01 (Recovery & Storage):** Application records and checkpoints are committed atomically in a single SQLite transaction with fault injection support. Overlapping backfills, restarts, and expired/foreign checkpoint handling (with incomplete coverage states) are thoroughly tested.
- **TEL-01 (Resilience & Telemetry):** Gateway interruption properly transitions upstream states while preserving local reads and restoring subscriptions. Trace context (`traceparent`) propagates successfully to the gateway, and structured logging excludes sensitive observation payloads.
- **REP-01 (Repository & Smoke Testing):** BFF project references only public SDK surfaces (`Moav.Client`), uses an isolated database location, and the automated smoke script (`scripts/m6-bff-smoke.mjs`) manages process isolation and cleanup.
- **Compliance:** `Moav.slnx` and `Directory.Packages.props` were left unmodified.
