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


Also see the original finding L1 in .agents/reviews/M4-gate-review.md. Delete packages/client/test/LatestTimeline/ entirely; the orchestrator removes its Moav.slnx entry.
