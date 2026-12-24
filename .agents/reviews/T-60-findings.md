### F1. The aggregate scan ignores client cancellation on main (deterministic test failure)
After T-45 merged (main 4bd7590), `tests/Moav.Gateway.Tests/History/Api/HistoryCancellationTests.cs:140`, `AggregateScanPinsFirstBoundaryAndHonorsCancellation(cancel: True)`, fails 6 times in 6: TimeoutException waiting for `store.Cancelled`.
- **What happens:** the client cancels the in-flight numericBuckets aggregate request while the store's scan is blocked, but the store never sees cancellation.
- **Why:** the aggregate scan path does not pass the request-aborted token down to the history store, or it swallows it.
- **History:** it passed in T-45's own worktree, so check what differs after the merge with T-43 and T-40 (pagination and query changes in `Queries.cs` and `RawHistoryEndpoints.cs`).
- **Fix:** propagate `HttpContext.RequestAborted` through the aggregate scan to the store, and make the scan observe it. Keep the test unchanged. Run the Gateway tests 3 times.
