T-54 is implemented and its checks pass, with nothing committed. There was no T-54 findings file to fix.

**Files**, all new:
- `src/Moav.Application/Requests/Execution/`: `RequestDispatcher.cs`, `RequestDispatcher.Execution.cs`, `ExecutionOutcomes.cs`, `RequestExecutionOptions.cs`.
- `tests/Moav.Application.Tests/Requests/Execution/`: an in-memory ledger, a test harness with a gated provider, and four test files.

**Results**
- **Tests:** Application 441/441 (four full runs after the last fix), Domain 107/107, Architecture 47/47.
- **Build and format:** the Release build has no warnings, and `dotnet format --verify-no-changes` is clean for both projects I touched. No npm files changed, so I skipped the npm checks.
- **Projects and packages:** none to add.

**Acceptance criteria**

| Criterion | What the code does |
| --- | --- |
| Committed work only | Work is read only from the ledger, and `Running` is committed before the provider is called. A failed `Running` write means no call. |
| Workers and ordering | Defaults are 4 workers and 100 pending. Each operation or group is first in, first out, and a blocked group doesn't hold up others. The 101st-request test runs against my in-memory ledger; the real limit is enforced by the ledger (T-53). |
| Deadlines | Expired queued work never runs. A timed-out handler that ignores cancellation keeps its worker and group slot until it exits, and its late result is recorded separately. |
| Cancellation | Queued, running, noncancellable and repeated cancels behave as specified. Races against success, failure and timeout each leave exactly one terminal revision. |
| Output and progress | Output is checked against the schema and the 1 MiB limit, and provider exceptions become bounded failures. Progress is written at most four times a second. |
| Restart recovery | Overdue work times out, incompatible work fails, and `Running` or `CancellationRequested` work becomes `Indeterminate` without being run again. |

I wrote the tests alongside the code rather than strictly first. A review pass then found a queued cancel that could miss the handler, a tight retry loop when the ledger failed, and a shutdown that could hang. All are fixed; the new tests for the first two failed before the fix.

**For T-55 and T-56**
- Call `Signal()` after committing a new request, and send cancel calls through `CancelAsync`.
- Use `RequestDeadlines.Resolve` at admission to apply the 30-second default and 120-second maximum.
- At shutdown, call `StopAsync` with the 15-second token. `DisposeAsync` alone does not wait for handlers.

**Choices to check**
- Progress writes are spaced 334 ms apart, not 250 ms, so the final update still fits within four per second.
- A provider exception is marked as an uncertain effect; a failure the provider reports itself is not.
- If the ledger is down when a handler finishes, the outcome is held in memory and retried. A restart before it is saved leaves the request `Indeterminate`.
