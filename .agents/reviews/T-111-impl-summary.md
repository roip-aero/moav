All six findings are fixed in the working tree (nothing committed), but the new Compose self-test, which covers L1 and M2, **has never been run**. `node scripts/compose-smoke.mjs --self-test` needed an approval I couldn't get. Run it before merging; it needs no Docker.

| Finding | Fix | Regression check |
| --- | --- | --- |
| **M1** load jobs pass despite loss | New `--release` mode, used by both `endurance.yml` jobs, fails on any supported-workload loss or missed target. `--smoke` now fails above the loss ceilings in `load-gates.json`. | Harness self-check, passing |
| **M2** no CI run of the served demo | The `compose` job now runs `npm ci`, installs Edge and runs the Playwright suite. | Compose self-test, **not run** |
| **M3** `notRun` hard-coded | Derived from the mode and completed duration. | Harness self-check, passing |
| **L1** BFF connection unproven | The smoke waits until `/health/ready` reports `primary` as `connected`. | Compose self-test, **not run** |
| **L2** no processor on Linux | Read from `/proc/cpuinfo`. | Harness self-check with made-up input, passing |
| **L3** duplicate tool key | Removed the duplicate and the unused `dotnet-coverage`. | Coverage self-test, passing |

**Results**
- **Task verify commands:** all six pass. The build has 0 warnings, and the self-check inside smoke passes 54/54.
- **Smoke:** the final code passed three times in a row.
- **Other checks:** `dotnet format --verify-no-changes` is clean. `npm test` passed once, not three times (712 client tests with 1 skipped, 268 demo tests, 2 root tests).
- **Fail-before-fix:** I didn't run the new checks against the old code.

**Also not run**
- `dotnet tool restore` and Playwright's `--list` (both needed approval).
- The Compose smoke and browser suite against Docker.
- A real `--release` endurance run, and CI itself.

**Before you merge**
- **Endurance will go red:** with `--release`, the scheduled job should fail while history loss and the latency misses remain.
- **Loss ceilings:** sustained and recovery are capped at 1% (measured 0). The peak burst is capped at 85% (measured about 75–78%), and the whole peak launch at 94% (measured 85–90%). A slower CI runner could exceed the peak figures. Lower them all once T-110 improves history throughput.
- **Release warm-up:** release runs wait one unmeasured minute before the first window. Raw-page queries ask for the last minute of history, so without it they would always come back short.
- **Docs for T-107:** "What exit codes mean" in the M9 performance README doesn't mention `--release` or the ceilings. I didn't edit it because it's outside this task's files.
