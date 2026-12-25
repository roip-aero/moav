The 15-minute run is still going. I'll continue when it reports, then write the README from its numbers and run the remaining verify commands.

All four blockers are fixed, and the five verify commands pass. The harness verdict is still unfavourable to the gateway: **five of the six latency targets fail somewhere in the evidence, and history loses reports at the sustained rate**.

| Verify command | Result |
| --- | --- |
| `dotnet build` (Release) | 0 warnings, 0 errors |
| `dotnet format --verify-no-changes` | clean |
| `--smoke` | exit 0, about 2.5 minutes, passed with findings |
| `--duration 00:15:00` | exit 0, passed with findings (run before a whitespace-only format fix) |
| `dotnet test` (Application tests) | 607 of 607 passed |

**Blockers**

A new `--self-check` mode plants each defect and requires the harness to report it (31 checks pass). Smoke runs it first.

- **B1, dead stream or client:** a live stream now fails the run if it delivers nothing, or goes quiet for its signal interval plus 1.5 s. One dropped batch no longer excuses any amount of missing data. Smoke's phases went from 4 s and 3 s to 6 s so a dead slow stream can be seen.
- **B2, history loss:** every break in the stored sequence, including the tail, is now counted exactly. In the new 15-minute run, 180,462 reports are missing: 2,552 counted in gap rows, 157,887 outside recorded coverage, 20,023 under compacted rows, and none claimed as complete.
- **B3, short raw pages:** they are counted, sized and reported as findings, and the row shows `incomplete` instead of `pass`.
- **B4, README:** it now gives p95 ranges and miss counts for all six targets in both endurance runs.

**Acceptance criteria**

- **Workloads and smoke:** all three profiles with sustained and overload phases. Smoke runs the peak burst for the mixed profile only, to stay under 3 minutes.
- **Output JSON and rate failures:** now also records short pages and the full history accounting.
- **Six targets, OTLP repeat, microbenchmarks:** reported pass or fail against unchanged targets. The benchmark matrix was not rerun.
- **Endurance:** 15 minutes rerun. The 2-hour and 8-hour runs are recorded as not run.
- **Process-kill tests:** unchanged and passing.
- **README:** rewritten, and it says which files came from the old harness.
- **Projects and packages:** unchanged. `scripts/load/Moav.Load.csproj` stays outside `Moav.slnx` and uses `BenchmarkDotNet`.

**Limits to know before accepting**

- **115-minute run:** not rerun, as instructed. Its "no undisclosed loss" result came from the old check and is marked **not verified**. Its short-page count (80 of 231) is inferred from sample counts.
- **Boundary tolerance:** lost reports have no stored receipt time, so up to 250 ms of loss where gap counting stops could pass as disclosed.
- **One slow smoke window:** my first smoke run had receipt p95 of 1,273 ms in one 6 s window; the next did not. I kept it as `smoke-slow-receipt.json` and did not look into the cause.
- **New files:** `HistoryAccounting.cs`, `SelfCheck.cs`, `StreamTracking.cs`, `Verdicts.cs` and `smoke-slow-receipt.json` are untracked. A review based on `git diff` will miss them unless they are added with `git add -N`.

Nothing is committed.
