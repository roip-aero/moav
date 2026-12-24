# M5 gate fix verification (main at `12ef48a`)

17 of the 18 findings are fixed with a regression test. M8 is partial: the fix is in place, but no test exercises it.

This is a static review. I did not build or run any tests, and the scratch clone for checking that tests fail without their fixes was not permitted. No project files were edited.

| Finding | Status | Evidence (fix; test) |
| --- | --- | --- |
| H1 Queued request past its deadline | FIXED | Every blocked Accepted request now sets the wake time, and elapsed deadlines are clamped (`RequestDispatcher.cs:311-317`, `:362`). Test: `GateTests.cs:9`. |
| H2 Dispatch during shutdown | FIXED | Dispatch closes synchronously (`ProviderHostedService.cs:64-68`, `:141`; `RequestDispatcher.cs:211-219`; `RequestDispatcher.Execution.cs:23`). Tests: `ShutdownTests.cs:14`, `GateTests.cs:146`. |
| H3 Late evidence lost | FIXED | Evidence is retried on its own and deduplicated (`RequestDispatcher.Execution.cs:162-177`; `GatewayLedger.cs:35-47`). Tests: `GateTests.cs:26` (success, failure, cancellation), `LateEvidenceTests.cs:13`. |
| H4 C# cleanup blocks a wait | FIXED | Foreground disposal is bounded and release continues in the worker (`RequestWatch.cs:98-109`, `:225-242`). `WaitAsync` uses this disposal (`RequestHandle.cs:144`). Test: `Moav.Client.Tests/RequestTests.cs:115`. |
| H5 List queries load payloads | FIXED | Summary-only projection (`SqliteRequestLedger.Reads.cs:69-73`, `:132-157`; `RequestQueryService.cs:31-49`). Test: `QueryTests.cs:10`. |
| M1 Unobserved callback exceptions | FIXED | All cancel paths use `CancelHandlerAsync` (`RequestDispatcher.cs:189`, `:198-208`, `:237`; `RequestDispatcher.Execution.cs:183`). Test: `GateTests.cs:63` (all three triggers). |
| M2 Throttled progress lost | FIXED | Progress is kept until the write is confirmed and is flushed before the terminal commit (`RequestDispatcher.cs:459-464`; `RequestDispatcher.Execution.cs:312-332`, `:402-403`). Tests: `GateTests.cs:96`, `:111`, `:161`. |
| M3 Terminal timestamp regresses | FIXED | The timestamp is assigned after the progress write and clamped to the previous revision (`RequestDispatcher.Execution.cs:118`; `RequestDispatcher.cs:439-443`, `:466-469`). Test: `GateTests.cs:127`. |
| M4 No output depth limit | FIXED | `ExecutionOutcomes.cs:51-52`. Test: `OutputDepthTests.cs:17` (depths 32, 33, 257). |
| M5 Nullable `allOf` rejected | FIXED | `NullDeclaration.cs:38`. Test: `NullableCompositionTests.cs:12`. |
| M6 Equivalent numbers differ | FIXED | `TryReadInt` in `SyntheticOperations.cs`. Test: `NumericExecutionTests.cs:9` (through admission and execution). |
| M7 TypeScript registration leak | FIXED | Release retries until confirmed or the connection ends, with a bounded foreground wait (`request-watch.ts:86-95`, `:230-267`). Test: `requests.test.ts:191`. |
| **M8 Completed IDs retained** | **PARTIAL** | A full scan prunes missing terminal entries (`request-watch.ts:166-192`), and a scan is forced every 500 completions (`:210-217`). `requests.test.ts:272` covers only pruning after a reconnect. |
| M9 Async callback rejection | FIXED | The callback is awaited inside the error boundary (`request-watch.ts:36`, `:158`, `:219-220`). Test: `requests.test.ts:234` (sync and async). |
| M10 Malformed outcomes accepted | FIXED | Required properties and consistency checks (`Requests.cs:89-91`; `RequestClient.cs:91-99`; `requests.ts:90-98`). Tests share one fixture: `RequestTests.cs:334`, `requests.test.ts:224`. |
| M11 Deadline starts before writer lock | FIXED | Acceptance is stamped inside the write transaction (`SqliteRequestLedger.Writes.cs:91`; `RequestAdmissionService.cs:27-37`, `:112`). Test: `AcceptanceTimeTests.cs:9`. |
| L1 Empty-collection filters | FIXED | The SDK normalizes selectors as the gateway does (`request-watch.ts:41-51`). Tests: `requests.test.ts:272`, `request-gateway.test.ts:31`. |
| L2 Single execution unproven | FIXED | `InvocationProbe` counts real executor entries. Tests: `RequestTests.cs:56`, `request-gateway.test.ts:72`. |

### M8. TypeScript broad request watches retain completed identities indefinitely

**Remaining gap:** The original scenario is a dashboard that stays connected, with no reconnect or notification gap. Only the 500-completion trigger at `request-watch.ts:210-217` handles that case, and no test reaches it. Removing or breaking the counter would leave the current tests passing.

**Minimal fix:** Add a fake-hub test to `requests.test.ts`:

1. Open an `{ all: true }` watch.
2. Emit 500 terminal notifications with distinct request IDs and consecutive `batchSequence` values, so no gap scan occurs.
3. Make the request listing return nothing, as if retention had purged the records.
4. Assert that a second listing scan happens after the 500th completion.
5. Notify the first ID again with the next sequence and assert that the callback receives it again, which shows the entry was pruned.

**Related risk to check while there:** this periodic scan lists every page of requests. If one of those reads fails, the error reaches `fail()` (`request-watch.ts:219-220`) and the watch is permanently faulted. Before this fix, a connected watch scanned only after a gap or reconnect. Consider retrying a failed periodic scan instead.

Remaining: M8
