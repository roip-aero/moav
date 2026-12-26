**T-117 is done: the failure was a timing assumption in the test, not an ordering defect in the C# SDK.**

**Root cause.** The test never read anything before dropping the connection. Under load, a live batch (sequence 1) could already be waiting in the buffer at that moment. The SDK deliberately keeps unread batches across a backfill reconnect, so the reader gets:

1. unread batches from before the outage (sequence 1 and up)
2. the recovered history (sequence 0)
3. new live batches

The first read was therefore a pre-outage batch. Live batches that arrive during recovery are held until the history has been published, so they can't get ahead of it.

**Acceptance criteria**
- **Real defect or test assumption:** test assumption. Forcing one live batch into the buffer before the disconnect reproduced your "Expected 0, got 1" in `complete`, `confirmed`, `pending` and `lagging`.
- **Same flaw elsewhere:** in that forced run, `full` also failed (`start` instead of `page`), because the queued batch filled its one-slot buffer. `LiveOverlapIsPublishedOnceAndGlobalSequenceHolesAreNormal` made the same "first batch is 0" assumption; I fixed it from reading the code, without reproducing its failure.
- **Fix:** the tests now check the three-part order above, using the connection generation to tell old batches from new. `full` empties the buffer while the recovery scan is paused.
- **Regression test:** `RecoveredHistorySitsBetweenBatchesQueuedBeforeTheOutageAndLaterLiveBatches` forces both a queued old batch and a live batch arriving during recovery. It failed when I temporarily let live batches skip the hold, and passes with the real code.
- **Restricted files:** `Moav.slnx` and `Directory.Packages.props` are unchanged.

**Files changed**
- `tests/Moav.Client.Tests/LifecycleTests.cs`: the fixes and the new test.
- `src/Moav.Client/Internal/Backfill.cs`: two internal, test-only counters (queued and held batches), with no change in behaviour.
- `src/Moav.Client/Selections.cs`: a doc comment stating the order readers can expect.

**Results**
- The Release build of the test project (which includes the SDK) has 0 warnings and 0 errors.
- The full client test project ran 606 tests: 604 passed, 2 skipped, none failed.
- `dotnet format --verify-no-changes` is clean for both projects.

I did not run the full gate with all suites in parallel, and a planned repeat loop of the lifecycle tests was blocked by permissions. The confidence that this is fixed comes from the forced reproduction rather than repeated runs. Nothing is committed.
