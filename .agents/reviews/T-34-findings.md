- **Missing `IHistoryStore` implementation, batch writing, and query methods**
  - *File path*: `src/Moav.Infrastructure.Sqlite/Storage/SqliteHistoryStore.cs` (and missing `src/Moav.Infrastructure.Sqlite/Writing/`)
  - *Concrete fix*: Implement `IHistoryStore` on `SqliteHistoryStore`, adding batch writing (`WriteBatchAsync`), catalog persistence (`SaveCatalogAsync`, `GetCatalogAsync`), signal/report queries (`QuerySignalsAsync`, `QueryReportsAsync`), recovery (`RecoverAsync`), retention (`ApplyRetentionAsync`), parent/pending tracking (`LookupParentAsync`, `SetPendingAsync`), and recorder lifecycle/coverage methods (`RecordLifecycleAsync`, `RecordLossAsync`, `GetCoverageAsync`) adhering to `history.md` §Persistence contract and ADR-001/007.

- **Missing Shared Adapter Tests & Failure Injection Tests**
  - *File path*: `tests/Moav.Application.Tests/History/SqliteWriting/`
  - *Concrete fix*: Add a test class inheriting from `HistoryContract` (e.g., `SqliteHistoryContractTests : HistoryContract`) running against isolated temporary database files, and add explicit tests for transaction atomicity, failure injection during batch commits, and batch retry idempotency as required by STO-01 and COV-01.

### Notes (non-blocking)
- The initial schema definitions, WAL mode configuration, user version handling, foreign key enforcement, and serialized writer coordination in `Schema.cs` and `SqliteHistoryStore.cs` correctly implement the foundational SQLite adapter setup and connection management requirements.
