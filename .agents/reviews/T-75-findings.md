### H1. Queued requests can remain Accepted indefinitely after their deadline

**File:** `src/Moav.Application/Requests/Execution/RequestDispatcher.cs:280`

`ReconcileAsync` determines that a queued request is still eligible. Its concurrency group is occupied, so `TryStartAsync` returns false. If the deadline passes between those checks and the calculation of `nextWake`, the dispatcher excludes that request from the timer because its deadline is already past.

If the occupying handler has timed out and ignores cancellation indefinitely, nothing guarantees another scheduling pass. The queued request can remain `Accepted` indefinitely.

**Minimal fix:** Include every blocked Accepted request when calculating the earliest wake time. Let `ScheduleWake` clamp an elapsed deadline to an immediate retry. Add a clock-controlled regression test that crosses the deadline between the two checks.

Violates OPS-02, T-54 and `docs/specification/requests.md:45`.

### H2. Shutdown can dispatch queued operations against a stopping provider

**Files:** `src/Moav.Gateway/Runtime/ProviderHostedService.cs:142–149`, `src/Moav.Gateway/Runtime/RequestRuntime.cs:85–104`

Provider shutdown and request shutdown start as independent tasks. Request shutdown also waits for activation and maintenance before calling `RequestDispatcher.StopAsync`.

During that interval, an existing handler can exit, free its concurrency slot and signal the dispatcher. Another Accepted request can transition to Running and invoke the provider after provider shutdown has begun. Closing admission does not prevent this dispatch.

**Minimal fix:** Introduce a synchronous dispatcher shutdown step that closes scheduling immediately. Invoke it before starting provider shutdown or awaiting maintenance. Drain existing executions afterwards.

Violates T-56 and `docs/specification/operations.md:17`.

### H3. Transient ledger failures permanently lose late execution evidence

**Files:** `src/Moav.Application/Requests/Execution/RequestDispatcher.Execution.cs:144–163`, `src/Moav.Application/Requests/Execution/RequestDispatcher.cs:240–247`

A handler ignores cancellation, its timeout commits, and it subsequently returns success. If `RecordLateEvidenceAsync` fails because SQLite is temporarily busy, the catch block retains only the transition decision in `unwritten`.

The retry calls `ApplyAsync`, which immediately returns when it encounters the terminal request. The retry entry is removed without recording `LATE_SUCCESS`.

This also affects late failures and cancellation acknowledgements.

**Minimal fix:** Retain late evidence independently from transition retries. Retry its persistence until confirmed, using an idempotent evidence identity to prevent duplicate records.

Violates OPS-02 and the separate late-evidence requirement in `docs/specification/requests.md:45`.

### M1. Provider cancellation callback exceptions are unobserved

**Files:** `src/Moav.Application/Requests/Execution/RequestDispatcher.cs:187,210`, `src/Moav.Application/Requests/Execution/RequestDispatcher.Execution.cs:175`

Explicit cancellation, shutdown and deadline expiry discard the task returned by `CancellationTokenSource.CancelAsync()`.

A provider can register a cancellation callback that throws. The resulting faulted task has no observer, so the exception bypasses the dispatcher’s fault reporting and can surface through the unobserved-task exception mechanism.

**Minimal fix:** Route asynchronous cancellation through a helper that observes and reports callback exceptions without delaying the authoritative transition or blocking the scheduler.

### M2. Throttled progress is silently lost on timeout and storage failure

**File:** `src/Moav.Application/Requests/Execution/RequestDispatcher.Execution.cs:131–140,370–382`

The progress worker clears `latest` before persistence succeeds. If the ledger write fails, the progress value is discarded. Completion also skips pending progress entirely when `expired` is true.

For example, a provider reports 90% immediately after a persisted 50% update, then reaches its deadline before the throttle interval expires. The terminal record can retain 50% permanently even though the dispatcher received a newer value.

**Minimal fix:** Retain the newest uncommitted progress until persistence succeeds or a newer update supersedes it. Include pending progress in the terminal transaction, including timeout, without adding another progress notification beyond the throttle limit.

Violates the latest-progress persistence requirement in `docs/specification/requests.md:49`.

### M3. Terminal timestamps can precede earlier lifecycle revisions

**File:** `src/Moav.Application/Requests/Execution/RequestDispatcher.Execution.cs:110–142`

`CompleteAsync` captures `observedAt` before acquiring the write semaphore. It subsequently flushes pending progress using a fresh timestamp and commits the terminal transition using the earlier `observedAt`.

A fast handler that reports progress immediately before returning can therefore produce a progress event at 12:00:00.010 followed by a higher terminal revision at 12:00:00.009. The terminal `UpdatedAt` regresses.

**Minimal fix:** Preserve the original observation time for deciding deadline eligibility, but assign the transition timestamp under the write semaphore after pending progress has been persisted. Ensure it is at least the previous revision’s timestamp.

