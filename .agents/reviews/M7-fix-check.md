**Scope correction:** your IDs match the **M5** gate review (`.agents/reviews/M5-gate-review.md`), not M7. T-75 to T-77 are the M5 gate fixes, and T-59 (which covers H6) is the M5 exit evidence. I verified the M5 findings. `M7-gate-review.md` reuses some of these IDs for different defects (fixed under T-98, T-99 and T-86), and I did not check those.

**Verdict:** all 18 are fixed in the current code, and each has a regression test.

**Limit of this check:** it is static. I ran no tests, because the test commands needed approval I didn't have. "FIXED" means the fix is in the code and the test, as written, would catch the failure. It does not mean the test passes today.

The ~30 tests cover 18 findings because most findings need only one targeted test, sometimes with several cases.

Paths: `Exec/` = `src/Moav.Application/Requests/Execution/`, `AppT/` = `tests/Moav.Application.Tests/`, `GwT/` = `tests/Moav.Gateway.Tests/Requests/`, `ts/` = `packages/client/`.

| Finding | Status | Fix | Test |
|---|---|---|---|
| H1 queued deadline | FIXED | `Exec/RequestDispatcher.cs:311-317`, `:362` | `AppT/Requests/Execution/GateTests.cs:21` |
| H2 dispatch during shutdown | FIXED | `Exec/RequestDispatcher.cs:211-219`; `src/Moav.Gateway/Runtime/ProviderHostedService.cs:141` | `GwT/Runtime/ShutdownTests.cs:14`; `GateTests.cs:158` |
| H3 late evidence lost | FIXED | `Exec/RequestDispatcher.Execution.cs:171-186`; `src/Moav.Gateway/Runtime/GatewayLedger.cs:35-47` | `GateTests.cs:42`; `GwT/Runtime/LateEvidenceTests.cs:50` |
| H4 C# cleanup hangs | FIXED | `src/Moav.Client/RequestWatch.cs:98-109`, `:225-242` | `tests/Moav.Client.Tests/RequestTests.cs:115` |
| H5 list memory | FIXED | `src/Moav.Infrastructure.Sqlite/Requests/SqliteRequestLedger.Reads.cs:69-73`, `:132-157` | `AppT/Requests/Sqlite/QueryTests.cs:10` |
| M1 cancel callback exceptions | FIXED | `Exec/RequestDispatcher.cs:198-208` | `GateTests.cs:79` |
| M2 progress lost | FIXED | `Exec/RequestDispatcher.cs:459-464`; `Exec/RequestDispatcher.Execution.cs:322-341` | `GateTests.cs:108`, `:123`, `:173` |
| M3 timestamps regress | FIXED | `Exec/RequestDispatcher.cs:439-443`, `:466-469` | `GateTests.cs:139` |
| M4 output depth | FIXED | `Exec/ExecutionOutcomes.cs:51-52` | `AppT/Requests/Outcomes/OutputDepthTests.cs:17` |
| M5 nullable `allOf` | FIXED | `src/Moav.Application/Catalog/NullDeclaration.cs:38` | `AppT/Catalog/NullableCompositionTests.cs:12` |
| M6 numeric determinism | FIXED | `providers/Moav.Provider.SyntheticUavA/SyntheticOperations.cs:68-81` | `GwT/Api/NumericExecutionTests.cs:91` |
| M7 TS registration leak | FIXED | `ts/src/request-watch.ts:255-292` | `ts/test/requests.test.ts:191` |
| M8 TS retained identities | FIXED | `ts/src/request-watch.ts:187-215`, `:236-242` | `ts/test/requests.test.ts:370`, `:272` |
| M9 async callback rejection | FIXED | `ts/src/request-watch.ts:179` | `ts/test/requests.test.ts:234` |
| M10 malformed outcomes | FIXED | `src/Moav.Client/RequestClient.cs:91-99`; `src/Moav.Contracts/Requests/Requests.cs:89-91` | `RequestTests.cs:334`; `ts/test/requests.test.ts:224` |
| M11 acceptance timing | FIXED | `src/Moav.Application/Requests/Admission/RequestAdmissionService.cs:28-38`; `SqliteRequestLedger.Writes.cs:91` | `AppT/Requests/Admission/AcceptanceTimeTests.cs:50` |
| L1 empty selectors | FIXED | `ts/src/request-watch.ts:59-69` (matches `src/Moav.Gateway/Hubs/SubscriptionDispatcher.Requests.cs:120-126`) | `ts/test/requests.test.ts:272` |
| L2 single execution unproven | FIXED | `GwT/Subscriptions/InvocationProbe.cs:24-41` | `RequestTests.cs:56`; `ts/test/request-gateway.test.ts:72` |

**Test-strength notes (not open gaps):**
- **H1:** the test depends on the exact number of clock reads. By tracing it, the old code would fail it, but a later refactor could leave it passing without exercising the race. I did not confirm this by reverting the fix.
- **H4:** the test covers `DisposeAsync`, not `RequestHandle.WaitAsync` directly. `WaitAsync` releases its watch through that same method.
- **H5:** the test uses the SQLite ledger directly, not the gateway wrapper. The summary-only read relies on `GatewayLedger.QueryAsync` passing the same query object through, which it does today. Copying that object would silently bring back full-record reads without failing this test.

Remaining: none
