APPROVED

All acceptance criteria for task T-48 (HIS-01, HIS-02, STO-02, API-01, SUB-01, REC-01, COV-01, operations resource ceilings) are fully satisfied by the changes in the worktree:
- **History APIs & Export:** Implemented robust cancellable history queries (signals, reports, aggregates, state transitions), availability, parent lookup, checkpoint recovery, and streaming export (CSV/ZIP with proper resource bounding and retry protection) in `HistoryClient.cs` and `RestTransport.cs`, thoroughly tested in `HistoryTests.cs`.
- **Report Subscriptions & Atomic Updates:** Added `IReportSubscription`, report handles, and atomic update support (`UpdateAsync`, `ReplaceAsync`) sharing a single hub connection while respecting snapshot ordering, delivery modes, and gap detection.
- **Independent Reconnect Recovery:** Replaced unconditional handle termination with robust verification (session, catalog revision, stream validity) and selective restoration (handling removed streams and `LiveOnly` vs snapshot options).
- **Historical Backfill & Coverage:** Implemented duration-bounded `HistoricalBackfill` with bounded live buffering, fixed recovery boundaries, complete-occurrence checkpoint advancement, deduplication (parent reference + signal ID), provenance retention, and persistence-lag rechecks.
- **Resource Ceilings & Concurrency:** Implemented 4-concurrent semaphore limiting for history readers with proper cancellation and disposal semantics.
- **Shared Files Respected:** `Moav.slnx` and `Directory.Packages.props` were left untouched.
