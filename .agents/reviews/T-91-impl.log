The ledger failure is fixed: the full Gateway test project passed 3 runs in a row, plus a 4th with your exact command (368 tests, 366 passed, 2 skipped, 0 failed). **One verify command, the walkthrough script, did not run this round** because `node` needs approval in this session.

**Cause.** The failing test held its lock using a 1 s `Task.Delay`, and the ledger gives up after 3 s. It starts in the first batch of parallel tests, while hosts compiling schemas are blocking thread-pool threads. I measured a work item waiting 2.2 s for a thread, so the delay resumed after 3.19 s.

The new demo tests weren't generating that load. They ran about 87 s after this test had finished, and it still failed with them filtered out. My best explanation is that adding test files changed the run order, but I haven't proven that.

**Fix.** Only `LockedLedgerTests.cs` changed: the lock hold and the blocked open now each run on their own thread. It still asserts that opening waits for the lock and then succeeds.

**Verify commands**

| Command | Result |
| --- | --- |
| Gateway build | 0 warnings, 0 errors |
| Gateway tests | 366 passed, 2 skipped |
| BFF tests | 68 passed |
| `@moav/client` build | passed |
| `npm test` | client 712 passed, 1 skipped; demo app 217 passed |
| `npm run lint`, `format:check` | passed |
| `node scripts/m8-walkthrough.mjs --output artifacts/m8/walkthrough.json` | **not run** |

`dotnet format --verify-no-changes` also passed for the Gateway test project.

The existing `artifacts/m8/walkthrough.json` shows all 12 steps passing, from a run at 08:55 local time today. Both `m8` scripts were last modified before that run, but please run the command yourself to confirm.

**Acceptance criteria**

| Criterion | Where it is covered | Evidence |
| --- | --- | --- |
| DEMO-01: three origins, signals, report references | walkthrough script | earlier run only |
| Interrupt and restore B; station scenario | walkthrough script | earlier run only |
| BFF-01: two consumers and standalone restarts | walkthrough script | earlier run only |
| APP-02: five operation outcomes | `OperationOutcomeTests.cs` | passed |
| OBS-02: four anomalies for each of three sources | `AnomalyCurrentStateTests.cs` | passed |
| SUB-01: gap for the stalled consumer only | `SlowConsumerTests.cs` | passed |
| Script exit code, JSON output, process cleanup | walkthrough and process scripts | JSON seen from the earlier run; failure exit and cleanup not checked this round |
| No OpenAPI drift | no `src/**` changes | Gateway tests passed |

No new projects or packages are needed for `Moav.slnx` or `Directory.Packages.props`. Nothing is committed.
