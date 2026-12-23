### H3. Retention can invalidate raw results without invalidating their coverage metadata

**Location:** `src/Moav.Gateway/Api/RawHistoryEndpoints.cs:56–59`, `src/Moav.Infrastructure.Sqlite/Storage/Recovery.cs:22–36`

The endpoint obtains coverage metadata and observations in separate database snapshots. The committed high-water mark protects against later inserts but does not protect against intervening deletions below that boundary.

Suppose metadata reports complete coverage through position 100. Retention then deletes positions 1–20 before the raw read starts. Position 100 remains valid, so the endpoint returns the reduced dataset with the earlier complete coverage and available interval.

**Minimal fix:** Read coverage and observations in a single SQLite read transaction, or capture and revalidate a retention generation and retry when it changes. Test the interleaving deterministically.

### H4. Retention can delete the active catalog and permanently disable recording

**Location:** `src/Moav.Infrastructure.Sqlite/Maintenance/Retention.cs:29–30,52–56`, `src/Moav.Infrastructure.Sqlite/Writing/Batch.cs:122`

Catalog collection assumes the revision belonging to the latest persisted report is the active revision. Gateway startup can activate a different, previously stored revision before writing its first occurrence.

For example, record under A, switch to B, then restart using A again. If maintenance expires the remaining old A occurrences before the new A session writes anything, it preserves B and deletes A. Every subsequent A batch fails with `Missing revision`. Live ingestion continues while history is lost.

**Minimal fix:** Pin the active catalog explicitly when configuring the recording session. Exclude that revision from collection until the session releases it. Add an A → B → A regression test.

### H6. Retention leaves permanently growing metadata outside effective cleanup

**Location:** `src/Moav.Infrastructure.Sqlite/Migrations/Schema.cs:48–49,69–73`, `src/Moav.Infrastructure.Sqlite/Maintenance/Retention.cs:31–57`

Retention removes reports, cascading signals and selected catalogs. It never removes or compacts `identities`, `batches`, `gaps`, `coverage` or `recorder_markers`.

At the required 300 reports/s, `identities` alone accumulates **25.92 million rows per day**, including observation references and indexes, even with one-hour retention. Eventually pressure cleanup can remove every available report while leaving the database over budget and still growing.

This undermines STO-02 and the rolling-retention storage model.

**Minimal fix:** Define bounded or compact representations for expired-reference tracking, retry deduplication and historical coverage evidence. Include their growth in pressure accounting and sustained storage measurements. Test repeated retention cycles after the observation population reaches steady state.

### H7. Recovery can exhaust gateway memory with a valid request

**Location:** `src/Moav.Contracts/History/Recovery.cs:8`, `src/Moav.Infrastructure.Sqlite/Storage/Recovery.cs:87–116`, `src/Moav.Application/IngestionOptions.cs:19`

Recovery defaults to 10,000 complete parent occurrences. The adapter materializes all parent payloads and all children before returning the page.

With the default permitted report size of 256 KiB, a valid page can contain approximately 2.44 GiB of parent JSON alone, before parsed JSON storage, child values, object allocations and response serialization. Concurrent recovery requests multiply this exposure. An out-of-memory failure can take down live ingestion alongside history.

**Minimal fix:** Add a practical decoded-byte or response-byte budget alongside the occurrence limit. Stop only between complete occurrences and return `HasMore`. Test large payloads and high child counts under constrained memory.

### M4. Two SQLite retention implementations produce different durable outcomes

**Location:** `src/Moav.Infrastructure.Sqlite/Writing/Recording.cs:90–118`, `src/Moav.Infrastructure.Sqlite/Maintenance/Retention.cs:11–62`

The store exposes a public `ApplyRetentionAsync` and a separate explicit `IHistoryMaintenance.ApplyRetentionAsync`.

Calling the concrete store directly produces individual one-tick gaps, retains superseded catalogs and measures accounting before commit. Calling the same operation through the maintenance interface executes different deletion, collection and accounting logic.

Consequently, a caller or test using the concrete type can establish materially different coverage and storage behavior from the production gateway.

**Minimal fix:** Keep one retention implementation and route both entry points through it. Apply the shared adapter contract to the same implementation used by production.

### M5. Restoration behavior changes depending on the caller’s static type

**Location:** `src/Moav.Infrastructure.Sqlite/Storage/Recovery.cs:62–63`, `src/Moav.Infrastructure.Sqlite/Restoration/RetainedPages.cs:11–27`

The concrete `ReadRestorationAsync` delegates directly to recovery. The explicit restoration interface contains additional logic for retained rows below the expiration frontier after receipt-clock rollback.

For retained positions 1 and 3 with expired position 2, paging after position 1 works through `IHistoryRestoration` but returns `Expired` through `SqliteHistoryStore`. The existing regression test explicitly selects the interface, leaving the other path broken.

**Minimal fix:** Consolidate restoration behind one implementation and test both access paths, or remove the misleading public overload.

### M6. The crash-coverage test does not exercise an unclean reopen

**Location:** `tests/Moav.Application.Tests/History/Contracts/HistoryContract.cs:155–162`

The test starts the recorder, records a clean stop, asserts complete coverage and then manually inserts an uncertain gap named `"crash"`.

This proves that an explicitly supplied uncertainty record changes the result. It does not prove that missing stop markers, incomplete checkpoints or interrupted writes produce honest coverage after reopening SQLite. The false-complete scenario in H2 can pass this test unchanged.

**Minimal fix:** Open a temporary-file store, record a start and a valid checkpoint, leave subsequent work unresolved, close without a stop marker and reopen. Assert complete coverage before the proven boundary and unknown coverage afterward.

### M7. Cancellation tests do not prove interruption of active SQLite work

**Location:** `src/Moav.Infrastructure.Sqlite/Storage/Recovery.cs:12–19`, `src/Moav.Infrastructure.Sqlite/Storage/Queries.cs:86–103`, `tests/Moav.Gateway.Tests/History/Api/HistoryCancellationTests.cs:46–56`

The SQLite reader executes synchronous commands and checks cancellation around operations and row iteration. There is no interruption mechanism for an active SQL statement.

A disconnected client can leave an expensive effective-time sort or omission count running, holding its read snapshot and potentially preventing WAL reclamation. The gateway cancellation test replaces the actual coverage read with a cancellable `Task.Delay`, so it proves token propagation only.

**Minimal fix:** Connect cancellation to active SQLite statement interruption or bound individual SQL operations sufficiently to guarantee timely cancellation. Test cancellation during real SQLite execution and verify that the reader and snapshot are released.

### L1. The TypeScript fixture test cannot detect several wire-contract regressions

**Location:** `packages/client/test/history-wire.test.ts:10–28`

The test casts parsed JSON directly to generated types and checks selected constants from the same fixture. It does not validate the fixture against the generated response structure or exercise actual gateway output.

For example, a changed response envelope or missing required observation property can escape this test while the asserted numeric string and timestamp remain unchanged.

**Minimal fix:** Validate the complete fixture against the generated schema or compile a structurally checked fixture, and compare it with the real gateway response used by the shared contract tests.

