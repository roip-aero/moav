## Critical

No critical findings identified.

## High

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

### H4. C# request cleanup can block a completed or cancelled wait forever

**Files:** `src/Moav.Client/RequestWatch.cs:95,213–229`, `src/Moav.Client/RequestHandle.cs:144`

`ReleaseWatchAsync` retries indefinitely while the connection remains current. `DisposeAsync` waits for that worker, and `RequestHandle.WaitAsync` disposes its watch before returning.

If the gateway repeatedly rejects or fails `Unsubscribe` while the connection remains healthy, a caller that already retrieved the terminal result never receives it. Local cancellation and registration timeout can also become stuck in cleanup.

**Minimal fix:** Bound foreground cleanup using the configured request timeout. Retain ownership of outstanding release attempts in a tracked background task until confirmation or connection termination.

Violates T-57 and `docs/specification/sdk.md:14–16`.

### H5. Request list queries can exhaust gateway memory with valid records

**Files:** `src/Moav.Infrastructure.Sqlite/Requests/SqliteRequestLedger.Reads.cs:67–72`, `src/Moav.Infrastructure.Sqlite/Requests/SqliteRequestLedger.Rows.cs:65–107`, `src/Moav.Application/Requests/Queries/RequestQueryService.cs:25–26`

The summary endpoint reads complete stored requests, including input and result JSON, parses and clones those documents, and only then projects them to summaries.

A legal 500-record page containing 1 MiB outputs and 256 KiB inputs represents approximately 625 MiB of raw payload before temporary strings, JSON metadata and cloning overhead. Concurrent list requests or broad SDK watch reconciliation can exhaust process memory despite the response containing no payloads.

**Minimal fix:** Add a summary-specific ledger projection that selects only summary fields and derives `hasResult` using `result IS NOT NULL`. Avoid constructing `StoredRequest` for list queries.

Violates the bounded-resource expectations in `docs/specification/operations.md:26–29` and `docs/specification/verification.md:30`.

### H6. The mandatory M5 crash and parity exit gate remains unimplemented

**Files:** `.agents/TASKS.json:2643–2654,2677–2682`, `docs/implementation/roadmap.md:54`, `docs/implementation/requirements.md:84–86`

T-59 remains `pending`. The reviewed change contains dispatcher recovery tests, SQLite reopening tests and separate SDK integration tests, but lacks the required process-level crash harness and integrated M5 parity evidence.

Consequently, the gate does not establish behavior when the process dies:

- Before the admission transaction commits.
- After acceptance commits but before dispatch.
- After Running commits.
- During CancellationRequested.
- After the terminal transaction commits.

The transition coverage table, common cross-SDK outcome verification and measured M5 repository verification results are also outstanding.

**Minimal fix:** Complete T-59 using the specified child-process barriers, persistent invocation counts, shared SDK cases and measured verification evidence. Keep OPS-03 partial until its M7 obligations are completed.

## Medium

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

### M4. Output validation omits the required nesting-depth ceiling

**Files:** `src/Moav.Application/Requests/Execution/ExecutionOutcomes.cs:48–50`, `src/Moav.Infrastructure.Sqlite/Requests/SqliteRequestLedger.Rows.cs:22`

Successful output is checked against byte size and schema, with no equivalent of the input depth check.

An operation with a permissive output schema can return a small JSON document nested more than 32 levels deep. The dispatcher accepts it. A sufficiently deep document can then exceed the serializer or ledger reader’s depth limit, making the result unreadable or preventing completion from committing.

**Minimal fix:** Enforce the depth-32 ceiling before validating or persisting provider output. Convert violations to `PROVIDER_OUTPUT_INVALID` with uncertain effect. Test depths 32 and 33 and a provider-created document deeper than the storage reader accepts.

Violates `docs/specification/operations.md:26`.

### M5. Explicitly nullable schemas using `allOf` reject valid results

**File:** `src/Moav.Application/Catalog/NullDeclaration.cs:38`

The null-declaration walker traverses `anyOf`, `oneOf` and local references, but skips `allOf`.

For example, the output schema `{"allOf":[{"type":"null"}]}` explicitly declares null and accepts it under JSON Schema. The operation nevertheless fails with `PROVIDER_OUTPUT_INVALID` because `declaresNullOutput` is false.

**Minimal fix:** Traverse `allOf` branches as well, retaining the prepared validator as the final validity check. Add cases for nested composition and local references.

Violates T-52 and OPS-02’s explicitly declared null requirement.

### M6. Equivalent numeric inputs can produce different synthetic execution outcomes

**File:** `providers/Moav.Provider.SyntheticUavA/SyntheticOperations.cs:72`

The fingerprint canonicalizer treats `5`, `5.0` and `5e0` as the same numeric value. JSON Schema integer constraints also permit mathematically integral values. The synthetic handler uses `JsonElement.TryGetInt32`, which rejects decimal and exponent spellings.

An otherwise valid `a.generate-sample` submission with `count: 5.0` can fail inside the provider, while `count: 5` succeeds. Retrying the former with the same key and the latter representation replays the failure.

**Minimal fix:** Read mathematically integral JSON numbers using exact decimal normalization and enforce the handler’s integer range after normalization. Exercise equivalent representations through admission and actual provider execution.

### M7. TypeScript watch disposal can leak gateway registrations

**File:** `packages/client/src/request-watch.ts:192–214`

Disposal removes the watch from the client’s tracking set and caches one unregister promise. If `Unsubscribe` fails transiently before releasing the gateway registration, subsequent disposal calls return the same rejected promise. The SDK no longer tracks the registration.

Repeated failures consume the connection’s subscription quota until disconnect, even while `activeSubscriptionCount` reports zero.

**Minimal fix:** Track pending releases until acknowledged or the connection generation ends. Retry transient failures with bounded foreground waiting and tested background cleanup.

Violates T-58’s independent cleanup requirement.

### M8. TypeScript broad request watches retain completed identities indefinitely

**File:** `packages/client/src/request-watch.ts:19,121–136,201`

Every observed request ID is stored in `#seen`, including terminal requests. Entries are removed only when the watch is disposed.

A permanently connected dashboard watching all requests accumulates every completed identity for its entire lifetime, even after the ledger’s retention process deletes the corresponding records.

**Minimal fix:** Expire completed entries using a retention-aware policy or prune them after authoritative scans establish that the records are gone. Preserve revision protection for unresolved requests.

Violates the bounded-resource requirement in `docs/specification/verification.md:30`.

### M9. Asynchronous TypeScript watch callbacks can cause unhandled promise rejections

**File:** `packages/client/src/request-watch.ts:136`

The callback is invoked synchronously and its return value is discarded. TypeScript permits an asynchronous function where a callback returning `void` is expected.

If an application supplies an async callback that rejects after an `await`, the surrounding reconciliation error handler cannot observe that rejection. In Node environments configured to terminate on unhandled rejections, this can terminate the consumer process.

**Minimal fix:** Accept callbacks returning `void | Promise<void>` and observe their completion inside the reconciliation error boundary. Test both synchronous throws and asynchronous rejections.

### M10. C# accepts malformed terminal outcomes as authoritative results

**Files:** `src/Moav.Client/RequestClient.cs:89–96`, `src/Moav.Contracts/Requests/Requests.cs:82–96`

C# validates the terminal status and result presence but does not require the completion timestamp, uncertainty indicator or a structured failure error.

A response containing a valid request identity and revision with `"status":"failed","outcome":{}` can be returned as a completed failure with a default timestamp and `EffectUncertain == false`. The TypeScript client rejects the equivalent response.

**Minimal fix:** Require mandatory outcome properties during deserialization and enforce consistent status, error and result combinations in both SDKs. Add shared malformed-outcome fixtures.

Violates the envelope-validation requirement in `docs/specification/sdk.md:18`.

### M11. Acceptance time and deadline are calculated before ledger contention

**Files:** `src/Moav.Application/Requests/Admission/RequestAdmissionService.cs:76–95`, `src/Moav.Infrastructure.Sqlite/Requests/SqliteRequestLedger.cs:81–94`

Admission captures `now` and calculates the deadline before acquiring the SQLite writer lock or starting the admission transaction.

A submission with a short timeout can wait behind another writer longer than its entire timeout, commit successfully, and immediately become TimedOut without ever receiving its execution budget after durable acceptance. The stored acceptance time also predates the actual admission transaction.

**Minimal fix:** Calculate acceptance time and deadline within the successful admission transaction after acquiring the writer lock and resolving the key and capacity checks. Add a blocked-writer test with controlled time.

Violates T-53 and T-54’s total deadline measured from acceptance.

## Low

### L1. TypeScript and gateway disagree on filters containing empty collections

**Files:** `packages/client/src/request-watch.ts:115–119,138–144`, `src/Moav.Gateway/Hubs/SubscriptionDispatcher.Requests.cs:119–135`

The gateway ignores empty collections when choosing the active filter. TypeScript chooses a filter based on property presence.

A caller passing `{ requestIds: [], all: true }` can receive a successful all-request subscription acknowledgement, while the SDK performs an empty request-ID snapshot and discards every notification.

**Minimal fix:** Normalize filters before registration or reject ambiguous filter objects consistently on both sides. Use the normalized filter for snapshot and notification matching.

### L2. Lost-acknowledgement integration tests do not prove single provider execution

**Files:** `tests/Moav.Client.Tests/RequestTests.cs:42–43`, `packages/client/test/request-gateway.test.ts:68–71`

Both SDK tests establish a single durable identity and a single Running transition. Neither counts actual provider invocations.

A dispatcher regression that invokes a provider twice after one Running commit could still satisfy both assertions.

**Minimal fix:** Instrument the synthetic executor with a test-only invocation counter or durable invocation log and assert exactly one invocation per accepted identity after replay.

This leaves part of the T-57 and T-58 acceptance criteria unproven.

---

**M5 exit verdict: NOT READY.** The dispatcher has deadline and shutdown races, late evidence can be lost, SDK cleanup can hang or leak registrations, and the mandatory T-59 crash-recovery and parity gate remains outstanding. This was a read-only static review. No files were edited and no test suites were executed.