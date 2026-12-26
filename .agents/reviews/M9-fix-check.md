I ran no builds, tests or load runs. "Covered by" means a test or evidence file exists, not that I ran it.

| ID | Status | Evidence | Test or evidence |
| --- | --- | --- | --- |
| C1 | FIXED | Adjacent losses merge into one counted gap (`HistoryRecorder.cs:363-389`). Gaps commit in the same transaction as the batch (`HistoryRecorder.cs:496-521`, `Batch.cs:139-152`). | `RecorderEvidenceTests.cs:53,73,99,205`; `SignalReadPathTests.cs:90,111`. README reports no lost history in five runs, but **those result files are not in the repo**. |
| H1 | FIXED | `uncertainFrom` is gone. Uncertainty is now bounded intervals that clear once the gap is stored (`HistoryRecorder.cs:87-101`, `:546-583`), and the API uses that check (`HistoryEndpoints.cs:148-151`). | `RecorderEvidenceTests.cs:121` (one failed batch, later history `Complete`), `:149`, `:178` |
| H2 | FIXED, cold-query limit RECORDED | Series cache in `SeriesCache.cs:59-70`, retention pacing in `HistoryMaintenance.cs:29`. The 2-hour log at `3c959fe` shows 24 of 24 windows passing, p95 521.6-571.1 ms. The cold cost of about 2 s is documented (performance README:104-105). | `AggregateReadPathTests.cs:251-345`, `RetentionPacingTests.cs:24`. The 2-hour result file is missing from the repo. |
| H3 | **PARTIAL** | Both durations ran. The 8-hour run failed and was not repeated after T-115, which the docs disclose (performance README:5-8, roadmap:89). The review also asked for the results to be committed, and they were not. | None in the repo: `endurance-2h.json`, `endurance-8h-release.json` and `endurance-2h-after-t115.json` are absent |
| M1 | FIXED, stale ceiling | `--release` fails on any loss or missed target (`Gates.cs:41-77`, `Program.cs:151-159`) and is used at `endurance.yml:35,63`. Smoke has loss ceilings, but the burst ones are still the pre-T-110 85% and 94% (`load-gates.json:2-7`), so a large burst regression would still pass. | `SelfCheck.cs:124-158` |
| M2 | FIXED | The `compose` job installs packages and Edge, then runs the served-demo suite (`ci.yml:148-151`). No CI result has been observed. | `compose-smoke.mjs:54-66` (self-test) |
| M3 | FIXED | `notRun` comes from mode and completed duration (`Gates.cs:24-39`, `Program.cs:207`). | `SelfCheck.cs:176-181` |
| M4 | FIXED | No shortfalls remain (`coverage-gates.json:2`), so the 90% and 85% targets now gate (`coverage.mjs:25-39`). I found no coverage-exclusion attributes in `src`. | M9 README:38-43 records core at 92.72% and the C# SDK at 88.10%. New tests include `SubscriptionStateMachineTests.cs` and `CatalogCompatibilityBranchTests.cs`. |
| L1 | FIXED | The smoke polls `/health/ready` and requires `primary` to be `connected` (`compose-smoke.mjs:15-26`, `:215-217`). | Self-test at `compose-smoke.mjs:28-47`. An earlier Compose pass is recorded, without kept output. |
| L2 | FIXED | Linux reads `model name` from `/proc/cpuinfo` (`Gates.cs:127-134`, `Program.cs:183`). | `SelfCheck.cs:183-186`. No Linux run is recorded. |
| L3 | FIXED | One `coverlet.console` entry, and `dotnet-coverage` is removed (`dotnet-tools.json:4-10`). | `coverage.mjs:244-249` (self-test) |
| L4 | FIXED | The sentence now links to the measurements and mentions missed targets (`verification.md:3`). | Performance README |

**Doc accuracy issues**

1. **Five result files are missing (main issue).**
   - Performance README:16-20 links `benchmark-final.json`, `endurance-15m-final.json`, `endurance-2h.json`, `endurance-8h-release.json` and `endurance-2h-after-t115.json`. None is on disk or in git history.
   - This makes three statements false: "Each JSON file records…" (:11), "the confirmation kept here" (:100) and "the JSON files here are copies" (:151).
   - `T-107-impl-summary.md` says the copy was left for you and gives the command. Its destination is the old T-107 worktree, so change that to this repo.
2. **"Passed a two-hour run" is slightly generous** (performance README:8, roadmap:89). That run did not use `--release` and ended "passed with findings". Its first raw-page window was incomplete, which `--release` counts as a failure. The README footnote discloses the incomplete window, but the roadmap does not.
3. **`development.md:89-90` is out of date.** It says coverage fails below the floors in `coverage-gates.json`. That file is now empty, and the targets are in `coverage.mjs`.

The main load claims are otherwise truthful:
- **8-hour run:** the log shows the series query missing in 84 of 96 windows, at 2,021-2,392 ms. The docs say it failed and was not repeated.
- **Cold query and startup:** the 2 s cold query and 3-minute startup are both documented (performance README:104-107).
- **Requirements:** I found no requirement marked passed that hides an unmet part. TST-02 and REL-01 are correctly Partial.

I checked only the series-query figures for the 8-hour and two 2-hour runs, plus the commit and receipt figures for the later 2-hour run, against the raw logs. Further reads outside the repo were blocked, so the other README figures are unverified, including the 8-hour commit maximum of 1,955 ms and the memory and database sizes.

Remaining: H3
