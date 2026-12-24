### F1. AggregateScanPinsFirstBoundaryAndHonorsCancellation(cancel: True) is intermittently failing (pre-existing, blocks this task)
`tests/Moav.Gateway.Tests/History/Api/HistoryCancellationTests.cs:140` times out waiting for `store.Cancelled` after the client cancels an in-flight numericBuckets aggregate request.
- **Where it fails:**
  - in this worktree (one of the verify runs);
  - always in one particular worktree folder (`C:/Workspaces/wt-gate`);
  - never in some fresh worktrees at the same commit.
- **Not the cause:** T-60 already added `RequestAborted` checks after each page read in `AggregateHistoryEndpoints.cs`, but the failure remains, so that wasn't it.
- **Likely cause:** a real race. For example:
  - cancellation arrives before or while the blocked store call is entered, and the blocked fake (`BlockedCoverage`) doesn't observe the token it was given; or
  - the endpoint calls the store with a token other than the linked request token; or
  - TestServer doesn't propagate client cancellation to `RequestAborted` until the response starts.
- **Fix:** find the actual race and make cancellation reach the store call deterministically. The production path must pass the request-aborted token into every store call of the aggregate scan. If the test fake is at fault, fix the fake so it observes cancellation correctly, without weakening the assertion.
- **Prove it:** run the filtered test (`-- --filter-method "*AggregateScanPinsFirstBoundary*"`) 30 times in a row with 0 failures, and report that in your summary.
