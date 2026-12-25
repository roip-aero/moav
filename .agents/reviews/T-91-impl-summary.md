T-91 is not ready to accept. The walkthrough script has never run, and the gateway test command fails on one test outside the files I own.

**By acceptance criterion**

| Criterion | Status | Evidence |
|---|---|---|
| DEMO-01: three origins and parent refs | Written, **not run** | `scripts/m8-walkthrough.mjs` |
| Interrupting and restoring B, station scenario change | Written, **not run** | same script |
| BFF-01: two consumers, then the three single-source modes | Written, **not run** | same script, with `scripts/m8-processes.mjs` |
| APP-02: success, schema rejection, cancel, timeout, invalid output | Passes | `Demo/OperationOutcomeTests.cs`, 5 tests |
| OBS-02: duplicate, late, malformed, no source time | Passes | `Demo/AnomalyCurrentStateTests.cs`, 12 cases |
| SUB-01: delivery gap only for the stalled consumer | Passes | `Demo/SlowConsumerTests.cs`, 1 test |
| Script exit code, JSON result, process cleanup | Written, **not run** | same scripts |

**Verify commands**

| Command | Result |
|---|---|
| Gateway build (Release) | Passed, 0 warnings |
| Gateway tests | **Failed:** 365 passed, 1 failed, 2 skipped |
| BFF tests | 68/68 passed |
| Client build | Passed |
| `npm test` | Passed: 712 client tests (1 skipped), 217 demo tests, no OpenAPI drift |
| `node scripts/m8-walkthrough.mjs --output artifacts/m8/walkthrough.json` | **Not run:** permission denied |
| `npm run lint`, `npm run format:check` | Passed |
| `dotnet format` on the gateway test project | Passed |

**What needs your action**

1. **Run the walkthrough.** `.agents/bin/claude-impl.sh` allows `Bash(node scripts/:*)`, which did not match this command; `Bash(node scripts/*)` probably would. I didn't work around the denial. The script passes lint and formatting, but expect possible runtime bugs on the first run.

2. **The failing test** is `LockedLedgerTests.OpeningWaitsForABriefExclusiveLockOnANewFile`.
   - It failed in every full-suite run, including with my Demo tests excluded, and passed when its class ran alone.
   - The ledger itself waited correctly: in a temporary diagnostic (since removed) it gave up after 3.2 s, matching its 3 s timeout.
   - My inference is that under the parallel suite, the test's 1-second check runs after that timeout has already expired.
   - The test is in `Requests/Hosting`, which I don't own, so I left it. Making its timed check independent of the busy test thread pool should fix it. I did not check whether it also fails on `main`.

**Changes**

All changes are new, uncommitted files: the two scripts, and in `tests/Moav.Gateway.Tests/Demo/` the three test files above plus a shared helper, `DemoGateway.cs`.

- **No backend changes:** the new tests passed on their first run and showed no gap, so there is no production fix or regression test. I did not break the behaviour on purpose to confirm they can fail.
- **BFF tests:** I added none under `tests/Moav.Examples.Bff.Tests/Demo`, so BFF-01 rests entirely on the script.
- **Projects and packages:** none needed in `Moav.slnx` or `Directory.Packages.props`.
