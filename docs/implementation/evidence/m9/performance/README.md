# M9 performance, endurance and process-kill evidence

Measured on 2026-12-25, on base commit `033619d` plus the uncommitted harness. **The gateway does not meet the supported
workload on this machine.** History loses reports at the sustained rate and in the peak burst, and **five of the six latency
targets fail** somewhere in the evidence. The sixth, admission to SDK receipt, missed once, in a 6 s smoke window. Targets
are unchanged.

## Which harness produced which file

A review found four faults in the first harness: smoke could not see a dead stream, the history-loss check did not examine
runs without a clean stop, short raw pages were dropped silently, and this README left out target misses. The harness was
fixed, and smoke and the 15-minute run were repeated.

| File | Harness |
| --- | --- |
| `smoke.json`, `smoke-slow-receipt.json`, `endurance-15m.json` | Fixed |
| `retention-115m.json`, `benchmark.json` and all other files | **First harness, not repeated** |

In the first-harness files, `undisclosedHoles: 0` does not show that no loss was silent, and a raw-page `pass` may cover
only the full pages. The databases were deleted, so the new check cannot be applied to them.

## Headline results

| Finding | Evidence |
| --- | --- |
| Sustained 300 reports/s, 15 min: 67% of admitted reports are missing from history (180,462 of 271,008). | `endurance-15m.json` |
| Of those, gap rows count 2,552. 157,887 lie outside coverage and 20,023 under compacted rows, so history answers "unknown". Coverage ends about 2.5 minutes into the run. | `launches[].reconciliation.history` |
| None of the missing reports in that run is claimed as complete. | same, `undisclosed: 0` |
| 115 min: 74% missing (1,528,899 of 2,077,227), of which gap rows count 5,197 (0.3%). Whether any of the rest is claimed as complete was **not verified**. | `retention-115m.json` |
| The loss also happens without the one-hour series query: 28% in 5 min, first loss at about 165 s. | `diagnostic-5m-without-series-query.json` |
| Peak burst (1,500 reports/s, 10 s): about 10,600 to 11,200 of 15,000 burst reports are lost from history. | `benchmark.json`, `smoke.json` |
| 20 series over one hour exceeds the SDK's 30 s timeout once the database has grown. Target 2 s. | `benchmark.json`, both endurance runs |
| Admission to commit p95 is 8 to 19 s in every endurance window. Target 2 s. | both endurance runs |

Admission kept up: the rate targets were met, with one exception in the 115-minute run (below).

A likely cause of the peak collapse, from reading the code and **not isolated by experiment**: each evicted report queues
one gap record, and each record is written in its own `synchronous=FULL` transaction before the next batch
(`src/Moav.Application/History/Recording/HistoryRecorder.cs`, `Offer` and `DrainAsync`). Overflow would then slow the
writer and cause more overflow. The slowdown with database size is consistent with index write cost, also not isolated.
Both are in gateway code, which this task does not change.

## Targets in the endurance runs

p95 in ms: range over the windows, and how many windows missed. Windows are 5 minutes.

| Measurement | Target | 15 min (3 windows) | Missed | 115 min (23 windows) | Missed |
| --- | --- | --- | --- | --- | --- |
| Admission to SDK receipt | < 250 | 109 to 120 | 0 | 110 to 158 | 0 |
| Admission to commit | < 2000 | 8,752 to 9,997 | **3** | 8,025 to 19,021 | **23** |
| Current query, 200 signals | < 100 | 7.8 to 37 | 0 | 4.9 to 252 | **3** (127.8, 225.4, 251.9) |
| Raw page, 10,000 observations | < 500 | 289 to 416 | 0, all 3 **incomplete** | 141 to 737 | **3** (737.2, 618.3, 657.8); 14 more incomplete |
| 20 series, one hour, 500 buckets | < 2000 | 30,015 | **3** | 30,008 to 30,029 | **23** |
| Parent lookup | < 200 | 166 to 251 | **1** (250.8) | 23 to 539 | **3** (211, 539, 288.1) |

**Incomplete** means some one-minute queries returned fewer than 10,000 observations. Those pages are not latency samples,
so the p95 covers only the full ones and the row is not a pass. In the 15-minute run, 9 pages were short (3 in each window,
5,775 to 9,500 observations). The 115-minute file did not record them; from the difference between raw-page and
current-query sample counts, 80 of 231 raw queries came back short, in 15 of 23 windows.

Samples per window: 9 to 11 for current, series and parent queries, 2 to 10 for raw pages, thousands or more for receipt and
commit. A p95 over 10 samples is its worst sample.

## Endurance and retention

| Run | Result | History missing / admitted | Notes |
| --- | --- | --- | --- |
| 15 min | exit 0, passed with findings | 180,462 / 271,008 | Database 916 MiB, WAL stayed 789 MiB, working set about 400 MiB |
| 115 min, 60 min retention | **failed, exit 1** | 1,528,899 / 2,077,227 | Database levelled at 3.4 GB, WAL stayed 2.1 GB, working set 406 to 454 MiB, one retention step per minute. Five targets missed (table above) |
| 2 hours | **not run** | | The 115 min run was the longest that fitted the tool's 2 h limit with setup and teardown |
| 8 hours (release) | **not run** | | |

The 115-minute run failed twice, and it was **not repeated** after the fixes:

- Window 15: one query got `410 CURSOR_RETENTION`, then counted as an error.
- Window 19: offered 295/s against 300/s. One sample read the source counter seconds before the other counters. The
  sampler now reads them together. The source's offered count is a function of elapsed time.

The stricter history and short-page rules have therefore not been exercised with rows actually expiring.

## Benchmark matrix (`benchmark.json`, first harness)

p95 in ms, export disabled except the last column. "F" marks a miss, "I" a row with a discarded short page. Phases: 90 s
sustained, 20 s overload, 30 s recovery, 10 s burst, 20 s after-burst.

| Sustained phase | Target | Interactive | Backend | Mixed | Mixed with OTLP |
| --- | --- | --- | --- | --- | --- |
| Admission to SDK receipt | < 250 | 112 | 98.8 | 110.1 | 110.3 |
| Admission to commit | < 2000 | 1212 | 1569 | 2644 F | 2166 F |
| Current query, 200 signals | < 100 | 19.5 | 15.7 | 16.6 | 69.9 |
| Raw page, 10,000 observations | < 500 | 156 I | 164 I | 206 I | 143 I |
| 20 series, one hour, 500 buckets | < 2000 | 30013 F | 30016 F | 30008 F | 30009 F |
| Parent lookup | < 200 | 60.6 | 61.6 | 57.3 | 47.2 |

In each sustained phase 1 of 3 raw pages was short (from the sample counts). In the recovery phases, commit p95 was 8.0 to
12.7 s and the series query again timed out; the other measured rows passed. After the burst, commit p95 was 7.8 to 9.9 s;
the series query did not complete inside the 20 s window (**not measured**). Peak-burst phases measure rate and SDK receipt
only. **Query rows have only 1 to 3 samples per phase** and are weak evidence.

Overload (gateway on one logical processor, one consumer not reading 2,000 streams, 32 query workers) showed visible
degradation and stayed under 2 GiB. History also lost reports during it.

## Commands

Run from the repository root. `scripts/load.ps1` and `scripts/load.sh` pass their options through.

```text
dotnet build scripts/load/Moav.Load.csproj -c Release
dotnet format scripts/load/Moav.Load.csproj --verify-no-changes
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --self-check
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --smoke
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 00:15:00
dotnet run --project scripts/load/Moav.Load.csproj -c Release
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --microbench
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 01:55:00
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 00:05:00 --without-series-query
dotnet test --project tests/Moav.Application.Tests/Moav.Application.Tests.csproj -c Release
```

Other options: `--seed` (default 105), `--retention-minutes`, `--output`, `--work-dir`. Raw output goes to
`artifacts/load/`; the files here are copies.

Results with the final code: build and format clean, self-check 31 passed, smoke exit 0 in under 3 minutes (about 2.5,
including the build), 15-minute run exit 0, 607 tests passed. The 15-minute run preceded a whitespace-only format fix.

## What exit codes mean

Exit 0 means no unexplained loss, no query error and every supported phase reached its rate (99%). **It does not mean the
targets were met.** Latency misses, short raw pages, disclosed loss and query timeouts are findings, and the JSON `status`
is then `passed-with-findings`.

The run fails on:

- a live stream that delivered nothing by the end of a phase, or has been quiet for longer than its signal interval plus
  1.5 s;
- missing delivered values beyond what the subscription disclosed (lost count, plus dropped or skipped batches at the
  largest batch size seen);
- a stored sequence break, or a tail after the last stored report, that history claims as complete;
- more reports absent from history than the recorder gave up;
- more reports never admitted than the ingestion queue held at stop, plus those in hand and generated after that sample.

`--self-check` plants each of these defects, and a short raw page, in synthetic input and requires the harness's rule to
report it. `--smoke` runs it first.

Two answers are findings rather than errors: an SDK 30 s timeout (recorded as a latency sample, so the row fails) and
`410 CURSOR_RETENTION` (the documented response when retention runs under a query).

## Other runs kept here

| File | What it shows | Change |
| --- | --- | --- |
| `smoke-slow-receipt.json` | Passed, but one 6 s window had receipt p95 1,273 ms, commit 5.1 s and parent 382 ms (Mixed with export). The next run did not. Cause not examined | None |
| `endurance-15m-first-attempt.json` | Failed: series query timeouts counted as errors | Timeouts are latency misses |
| `smoke-failed-overlapping-shutdown.json` | Failed: backend burst admitted 1,433/s while the previous gateway was still stopping | Launches no longer overlap |
| `smoke-failed-short-overload.json` | Failed: no degradation within a 2 s overload | Overload is held until the gateway's counters show it, at most five times longer |

## Process-kill tests

`tests/Moav.Application.Tests/Recovery/` kills a child process at a signalled point, not after a delay: after a parent
row, a child row and before the position advances in a 3,000-report batch; just after commit; inside retention after the
delete; and inside first and changed catalog initialization. It asserts no partial batch or retention step, clean
integrity and foreign-key checks, coverage that ends at the last checkpoint, and a successful retry. These test the
SQLite store directly, not a whole gateway process, and do not simulate power loss.

Microbenchmarks of extraction and SignalBatch serialization are in [`microbenchmarks.md`](microbenchmarks.md).

## Limits

- Machine: Intel Core Ultra 7 265 (20 logical processors), 32 GB, NTFS. The gateway child was limited to 4 logical
  processors and a 2 GiB heap. Clients, collector and gateway shared the machine, and other load was not controlled. The
  drive type was not verified.
- Results vary between runs. An earlier benchmark lost 9,900 reports in the Interactive sustained phase
  (`benchmark-earlier.json`); the final one lost none there.
- Receipt times of lost reports are not stored. Where gap counting stops, the history check lets coverage reach 250 ms
  further, so up to that much loss at the boundary could pass as disclosed.
- A compacted gap row counts nothing. Reports under one are totalled as unknown, not checked one by one.
- A stream that dies and recovers inside one phase is caught only for modes that owe every value, not for `Latest`.
- Short raw pages in the first seconds of a launch are expected, because a minute of history does not exist yet. The
  harness does not separate these from loss.
- `--smoke` runs sustained, overload and recovery for all three profiles but the peak burst **only for Mixed**, to stay
  under three minutes. Its 6 s windows check correctness, not latency.
- Commit latency is read by an independent reader polling every 100 ms, so it over-states by up to 100 ms.
- The seeded hour holds one 25-signal report at 5/s. The one-hour series query reads those signals.
- Burst clients connect just after the provider starts, so the first moments of the burst are not in receipt latency.
- Overload comes from confining the gateway, a stalled consumer and query pressure, not from a higher source rate. No
  history query was refused.
- After a failed run the databases are deleted and only gateway logs are kept.
