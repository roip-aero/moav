## M4 gate fix verification

On current `main`, H1, H4 and L1 are only partly fixed; every other reviewed finding is fixed (H11 skipped). This is a static review: I ran no tests, so "test" below means a test exists whose assertions cover the scenario, not that it passes.

| Finding | Status | Fix | Test |
|---|---|---|---|
| C1 | FIXED | `NumericAccumulator.cs:72-85` (declared float type, 512-digit bounds, cancellation checks) | `BucketTests.cs:24-39` |
| H1 | **PARTIAL** | `HistoryEndpoints.cs:89-92`, `HistoryRecorder.cs:169-182` (checkpoint on request) | `HistoryApiTests.cs:437` (idle recorder, no SDK) |
| H2 | FIXED | `Selection.cs:105-109` | `SubscriptionHandleTests.cs:425` |
| H3 | FIXED | `history-validation.ts:176-179` | `history-wire.test.ts:156` |
| H4 | **PARTIAL** | `recovery.ts:34-53` (two passes) | `recovery.test.ts:268` (lag always 0) |
| H5 | FIXED | `recovery.ts:60-61`, `Backfill.cs:191-194` | `recovery.test.ts:278`, `LifecycleTests.cs:678,795` |
| H6 | FIXED | `subscription.ts:851-863`, `client.ts:1065` | `subscription.test.ts:353` |
| H7 | FIXED | `SubscriptionDispatcher.cs:218,617-624` | `DispatcherRaceTests.cs:303` |
| H8 | FIXED | `subscription.ts:564-567` | `subscription.test.ts:527` |
| H9 | FIXED | `Backfill.cs:74-85,195-200` | `SubscriptionHandleTests.cs:475` |
| H10 | FIXED | `Selection.cs:181`, `SignalSubscription.cs:681-689` | `SubscriptionHandleTests.cs:495` |
| M1 | FIXED | `subscription.ts:757,822-823` | `recovery.test.ts:288` |
| M2 | FIXED | `subscription.ts:349,1190` | `subscription.test.ts:555` |
| M3 | FIXED | `RawHistoryEndpoints.cs:91,116` (metadata carried in the cursor) | `HistoryApiTests.cs:401-404` |
| M4 | FIXED | `HistoryExport.cs:52-69` | `StreamingTests.cs:28,102-116` |
| M5 | FIXED | `HistoryExportBundle.cs:117-131` | `ExportTests.cs:123,137-138` |
| M6 | FIXED | `ExportStream.cs:24-74`, `RestTransport.cs:108-119` | `HistoryTests.cs:137-199` |
| M7 | FIXED | `AggregateHistoryEndpoints.cs:45-51,128-133` | `HistoryCancellationTests.cs:103-164` |
| M8 | FIXED | `history.ts:111-121` | `recovery.test.ts:237` |
| L1 | **PARTIAL** | `LatestTimeline/Program.cs` | `delivery.test.ts:85-137` |

### H1. Reconnect backfill can still fail on a healthy gateway

**Remaining gap:**
- `CheckpointAsync` silently does nothing while any admission is in flight (`HistoryRecorder.cs:174-177`). With uncommitted items, it only advances to the oldest one.
- The endpoint skips the checkpoint when the requested `to` is later than gateway time (`HistoryEndpoints.cs:89`). The SDKs take `to` from the client clock, so a client that is slightly ahead can get `unknown` coverage.
- TypeScript throws at once on any status other than `complete` (`recovery.ts:43-50`).
- C# rechecks only once, after at most 1 s, and with no delay if lag was 0 (`Backfill.cs:227-231`).

**Minimal fix:** In both SDKs, retry `availability` for the same pinned range while coverage is `unknown` with no gaps, with a short delay, until the existing recovery deadline. Still fail at once on `partial` or gaps. Test `unknown` several times followed by `complete`, and a client clock ahead of the gateway, against the real SQLite recorder.

### H4. TypeScript recovery can still wait forever for a quiet gateway

**Remaining gap:**
- The fixed boundaries are in place, but the second pass loops until `!degraded && recordingLagMs == 0` (`recovery.ts:51-52`).
- Under continuous writes, lag may rarely be exactly 0.
- `degraded` stays set after any recorder loss or failure for the life of the process (`HistoryRuntime.cs:25`). After one, every TypeScript backfill polls until it times out, even if the loss is outside the requested range.
- C# doesn't loop, but marks recovery incomplete for the same two conditions (`Backfill.cs:152,233-236`).

**Minimal fix:** Decide from the pinned interval's coverage alone. `complete` with no gaps already means everything received before `to` is committed, because the checkpoint stops at the oldest uncommitted receipt. Remove the lag and `degraded` conditions in both SDKs. Add tests with permanently nonzero lag and with `degraded: true` but complete coverage.

### L1. Latest coalescing is not proven against the real dispatcher

**Remaining gap:** The new test would catch a queue that stopped coalescing. It would not catch a timing or drain bug in `SubscriptionDispatcher.DeliverAsync`, because the helper runs its own loop instead. `HubTests.cs:250` does use the real gateway, but only checks for one observation per stream per batch and some skipped sequences, not exact identities or interval boundaries.

**Minimal fix:** See below.

### LatestTimeline: replace it

It is not a sound test design:
- **It copies the logic under test.** `Program.cs:27-44` reimplements the delivery loop, using only `LiveState` and `BatchTiming`.
- **The TypeScript side proves little.** The test sets `at` from the C# output and checks that the client passed those batches through (`delivery.test.ts:121-131`). Apart from the discontinuity count, it is a C# test run through TypeScript.
- **It is costly and fragile.** Vitest runs `dotnet run -c Release` with a 90 s timeout, and the csproj compiles the gateway's internal `Batching.cs` as a linked file.

**Replacement:**
1. Add a test in `Moav.Gateway.Tests` that drives the real dispatcher with `FakeTimeProvider` and a recording client. Emit at 0, 50, 99, 100 and 199 ms, and assert the exact identities delivered at each boundary.
2. Delete the helper project and its `Moav.slnx:12` entry.
3. Keep the TypeScript ingestion-sequence test (`delivery.test.ts:62`). If TypeScript needs the same timeline, have both tests read one checked-in JSON fixture.

### Outside the listed findings
Historical backfill probably reports incomplete for any subscription that has been live longer than `durationMs`. The checkpoint does not advance during live delivery, so the scan meets commits older than the window. C# flags this and carries on (`Backfill.cs:191-194`). TypeScript throws, even if the old commit belongs to an unrelated stream (`recovery.ts:60-61`), and falls back to a snapshot. This follows from the code but I haven't reproduced it, and no test I saw covers a long-lived subscription. It is worth a follow-up task.

Remaining: H1, H4, L1
