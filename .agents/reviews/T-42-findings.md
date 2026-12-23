### H2. Recorder checkpoints can certify missing data as complete

**Location:** `src/Moav.Gateway/Runtime/HistoryRuntime.cs:65–69`, `src/Moav.Application/Ingestion/ReportPump.cs:24–30`

Maintenance establishes positive continuity through the current wall-clock time whenever the recorder appears idle. That check excludes reports already stamped with receipt times that are waiting in the ingestion channel or undergoing validation.

A report received at 12:00:59 can remain in processing when maintenance checkpoints at 12:01:00. A crash immediately afterward loses the report, but reopening the database returns complete coverage for its receipt interval.

This violates COV-01 and the positive-evidence requirement in `history.md`.

**Minimal fix:** Establish an ordered receipt watermark through ingestion and recording. Persist the checkpoint only after all preceding admissions and loss evidence have been resolved durably. Add a crash-and-reopen test with ingestion deliberately blocked.

### H5. SQLite contention bypasses the configured transient retry policy

**Location:** `src/Moav.Application/History/Recording/HistoryRecorder.cs:263–268`, `src/Moav.Infrastructure.Sqlite/Storage/SqliteHistoryStore.cs:49–65`

The recorder retries database exceptions only when `DbException.IsTransient` is true. The repository’s Microsoft.Data.Sqlite 10.0.16 assembly does not override that property, and the adapter does not translate SQLite busy or locked errors.

A competing transaction that outlasts the SQLite command timeout causes the recorder to abandon the entire batch after one attempt, even if the lock clears immediately afterward. The configured retry count and backoff have no effect on this failure.

The existing retry tests use a simulated writer and do not establish SQLite behavior.

**Minimal fix:** Translate retryable SQLite error codes into an application-owned transient storage exception inside the adapter. Exercise the real adapter with a competing lock released during backoff.

### M1. Pending-parent detection returns 404 for legitimate in-flight observations

**Location:** `src/Moav.Gateway/Api/HistoryRecoveryEndpoints.cs:85–114`, `src/Moav.Application/History/Recording/HistoryRecorder.cs:82–101`

Pending status is inferred from cumulative counters, sequence numbers and the latest live arrival. The recorder does not maintain exact membership for queued and in-flight references.

Block the writer on occurrence 1 with capacity one. Enqueue occurrence 2, then enqueue 3, evicting 2. Because `Lost` is now nonzero, occurrence 1 no longer satisfies the inferred pending condition. Its durable lookup returns unknown and the endpoint responds with 404 while the write is still running.

A rejection followed by multiple accepted occurrences on the same stream creates another false-negative path.

**Minimal fix:** Maintain a bounded exact pending-reference set covering publication, queueing and in-flight writes. Remove references on commit, eviction or definitive failure. Exercise both scenarios through REST.

### M2. Shutdown abandons the recording worker and can leave faults unobserved

**Location:** `src/Moav.Application/History/Recording/HistoryRecorder.cs:291–320`, `src/Moav.Gateway/Runtime/HistoryRuntime.cs:91–108`

Timeout and cancellation set `aborted`, discard the task returned by `stop.CancelAsync()` and return without observing the worker’s eventual completion. Subsequent completion calls return immediately. Disposal then disposes the cancellation source.

If an outstanding SQLite operation finishes or throws after the shutdown deadline, it can race disposal of the store’s writer semaphore. The worker exception can remain unobserved, and a late successful commit is never reconciled with recorder accounting.

The interrupted-shutdown test checks counters but does not establish worker termination or resource release.

**Minimal fix:** Preserve bounded host shutdown while retaining ownership of the worker and cancellation task until completion. Observe late failures and defer disposal of resources still in use. Test a writer that ignores cancellation and subsequently faults.

### M3. Uncertainty is applied globally rather than to the affected receipt interval

**Location:** `src/Moav.Gateway/Api/HistoryEndpoints.cs:78–88`, `src/Moav.Application/History/Recording/HistoryRecorder.cs:120–128,227–233`

Once the recorder sets `Uncertain`, every subsequent metadata request reports unknown continuity, regardless of the requested interval. The flag is never cleared during the session.

A failed write at 14:00 makes a previously proven complete interval from 10:00–10:05 appear unknown. Even an independently established retention gap can lose its partial classification. Restarting the gateway changes the classification again because the in-memory flag resets.

**Minimal fix:** Track uncertainty against receipt intervals or an earliest unresolved receipt watermark. Combine that evidence with persisted coverage only when the requested interval intersects it.

### L2. Configuration validation accepts retention durations that break runtime arithmetic

**Location:** `src/Moav.Gateway/Composition/HistoryOptions.cs:39–51`, `src/Moav.Gateway/Api/HistoryEndpoints.cs:62–63`

`RetentionMinutes` is checked only for positivity. A value such as `2147483647` passes that check but exceeds the representable date range when subtracted from the current UTC date. Availability requests then return storage-unavailable errors, and maintenance encounters the same arithmetic problem.

**Minimal fix:** Validate an explicit supported upper bound for retention and cover oversized values in `--validate-config` tests.

---

This was a read-only static review. No files were edited and no test or benchmark suite was executed.

**M3 exit verdict: NOT READY** — The required T-40 feasibility evidence is missing, and the implementation can falsely certify coverage, silently omit retained-query results, lose recording after catalog rollback, and accumulate unbounded storage metadata. These are milestone-blocking correctness and durability defects.
