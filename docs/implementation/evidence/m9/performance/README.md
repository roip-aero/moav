# M9 performance, endurance and process-kill evidence

Targets are those of [verification](../../../../specification/verification.md#workloads) and are unchanged.

**Result.** None of the five runs listed below lost history or had an unexplained loss. Five of the six latency targets
passed in every phase and window that could be measured. **The eight-hour release run failed**: the 20-series one-hour
query missed its 2 s target in 84 of 96 windows, and in 12 of 24 windows of the two-hour run on the same build. A fix
(T-115) followed; a two-hour run after it (without `--release`) met every latency target in all 24 windows, with one
incomplete raw-page window in its first five minutes, but **the eight-hour run was not repeated after it**.

All figures are p95 from 2026-12-25 and 2026-12-26 on one Windows 11 machine (Intel family 6 model 198, 20 logical
processors). Each JSON file records the machine, build, seed (105), dataset revision (`benchmark-r1`), rates, samples and
resource readings. The tables here were read from the harness console output of the same runs.

| File | Build | Run | Harness status |
| --- | --- | --- | --- |
| [`benchmark-final.json`](benchmark-final.json) | `eef9c5b` | Benchmark matrix | passed with findings |
| [`endurance-15m-final.json`](endurance-15m-final.json) | `eef9c5b` | 15 minutes | passed with findings |
| [`endurance-2h.json`](endurance-2h.json) | `eef9c5b` | 2 hours, 60 minute retention | passed with findings |
| [`endurance-8h-release.json`](endurance-8h-release.json) | `eef9c5b` | 8 hours, `--release` | **failed** |
| [`endurance-2h-after-t115.json`](endurance-2h-after-t115.json) | `3c959fe` | 2 hours, after the series query fix | passed with findings |

`eef9c5b` predates the series query and retention changes of T-115. Later changes to the client recovery code (T-117)
and the demo UI (T-116) are not covered by any run here.

## Endurance targets

Range over 5 minute windows, in ms. "Missed" counts windows above the target.

| Measurement | Target | 15 min, `eef9c5b` (3) | 2 h, `eef9c5b` (24) | 8 h release, `eef9c5b` (96) | 2 h, `3c959fe` (24) |
| --- | --- | --- | --- | --- | --- |
| Admission to SDK receipt | < 250 | 110.5 to 111.2 | 110.0 to 111.2 | 109.3 to 111.2 | 110.9 to 112.7 |
| Admission to commit | < 2000 | 215.1 to 216.1 | 215.8 to 1,888.7 | 215.1 to 1,955.3 | 215.3 to 941.2 |
| Current query, 200 signals | < 100 | 10.1 to 16.6 | 5.6 to 17.8 | 5.4 to 31.1 | 7.2 to 18.3 |
| Raw page, 10,000 observations | < 500 | 95.3 to 107.2 ¹ | 92.2 to 113.7 ¹ | 93.0 to 156.3 | 88.4 to 109.5 ¹ |
| 20 series, one hour, 500 buckets | < 2000 | 1,488 to 1,557 | 1,512 to 2,161, **12 missed** | 1,521 to 2,392, **84 missed** | 522 to 571 |
| Parent report lookup | < 200 | 19.7 to 29.6 | 18.9 to 35.4 | 19.3 to 52.3 | 20.5 to 30.3 |

No other row missed in any window.

¹ The first window is **incomplete**, not passed: two or three raw pages held fewer than 10,000 observations because
history did not yet hold a full queried minute. Those pages are left out of the p95.

Admission to commit came within 45 ms of its target in one window of the eight-hour run.

### Loss and resources

Every window admitted 300 reports/s and recorded `history lost 0`. Queries answered with `410 CURSOR_RETENTION`, the
documented response when retention runs under a query, are listed as findings and are not latency samples.

| Run | Gateway working set | Database | WAL |
| --- | --- | --- | --- |
| 15 min | 396 to 426 MiB | 486 to 1,319 MiB, still growing | 69 to 70 MiB |
| 2 h, `eef9c5b` | 350 to 562 MiB | levels off near 5,165 MiB after window 12 | 68 to 135 MiB |
| 8 h | 395 to 579 MiB, no upward trend | 5,158 MiB at window 12, 5,168 at window 38, 5,202 at window 96 | 69 to 137 MiB |
| 2 h, `3c959fe` | 438 to 542 MiB | levels off near 5,165 MiB | 66 to 111 MiB |

The eight-hour database grew by 34 MiB in its last four windows after staying at 5,168 MiB. The cause was not examined.
The JSON files also hold GC, thread, subscription and backlog samples. They were not analysed for this record.

## Benchmark matrix (`eef9c5b`)

Sustained phase, 300 reports/s:

| Measurement | Target | Interactive | Backend | Mixed | Mixed with OTLP export |
| --- | --- | --- | --- | --- | --- |
| Admission to SDK receipt | < 250 | 115.4 | 102.9 | 111.0 | 112.7 |
| Admission to commit | < 2000 | 215.4 | 215.9 | 217.3 | 217.4 |
| Current query, 200 signals | < 100 | 16.8 | 7.0 | 22.3 | 18.6 |
| Raw page, 10,000 observations | < 500 | 125.1 incomplete | 104.3 incomplete | 124.7 incomplete | 94.1 incomplete |
| 20 series, one hour, 500 buckets | < 2000 | 1,883.4 | 1,942.3 | 1,891.8 | 1,920.5 |
| Parent report lookup | < 200 | 31.1 | 34.0 | 26.1 | 27.7 |

Each incomplete raw row had two short pages for the reason in ¹ above.

After overload (recovery) and after the 1,500 reports/s burst (after-burst):

| Measurement | Target | Recovery I / B / M | After-burst I / B / M |
| --- | --- | --- | --- |
| Admission to SDK receipt | < 250 | 119.2 / 102.2 / 110.9 | 115.7 / 102.8 / 111.4 |
| Admission to commit | < 2000 | 216.5 / 215.9 / 215.1 | 214.2 / 216.4 / 218.1 |
| Current query | < 100 | 49.8 / 17.0 / 32.2 | 13.5 / 18.5 / 11.8 |
| Raw page | < 500 | 151.1 / 92.3 / 94.0 | 160.8 / 147.5 / 168.5 |
| 20 series, one hour | < 2000 | 1,458.9 / 1,451.9 / 1,459.8 | 1,595.0 / 1,704.6 / 1,594.1 |
| Parent lookup | < 200 | 19.0 / 101.7 / 50.7 | 54.4 / 68.1 / 32.8 |

The peak bursts admitted 1,499.6 to 1,499.8 reports/s and lost no history. Query rows in these phases have 10 to 16
samples, and about 45 in the sustained phase, so their p95 is close to the worst sample.

## The series query fix (T-115)

The eight-hour miss appears once retained history reaches its full size. T-115 caches rows that a long query has already
read. Its own 5 minute run on a prefilled 60 minute database (`--prefill-minutes 60`) measured:

| Measurement | Before | After |
| --- | --- | --- |
| 20 series, one hour, p95 | 3,487 ms | 532 ms (maximum 2,010 ms) |
| Reports lost after the restart | 1,370 | 0 |

The lost reports came from the retention purge holding the writer after a restart. The output files of that run are not
kept in the repository. The two-hour run at `3c959fe` is the confirmation kept here.

## Known limits of the query results

- The speed after T-115 depends on an in-memory cache. The first query for a selection, or the first after a restart,
  still takes about 2 s. Selections that push each other out of the cache also read from the database.
- Gateway startup on a 5 GiB database takes about 3 minutes, because it rebuilds current state from retained history.
  Nothing is received in that time.
- The faster aggregate path covers received-time queries without a previous value, for 2 to 256 signals. Aggregate
  queries by effective time or source time over a full hour were **not measured** and may be slow.
- Not measured at all: the report-history queries.

## Earlier attempts

Kept for history. These files and their figures are superseded by the runs above.

| File | Run | Outcome then |
| --- | --- | --- |
| [`smoke-failed-short-overload.json`](smoke-failed-short-overload.json), [`smoke-failed-overlapping-shutdown.json`](smoke-failed-overlapping-shutdown.json) | First smoke runs | Failed for harness reasons, since fixed |
| [`smoke.json`](smoke.json), [`smoke-slow-receipt.json`](smoke-slow-receipt.json) | Smoke | Passed with findings. One window had receipt p95 1,273 ms, cause not examined |
| [`benchmark-earlier.json`](benchmark-earlier.json), [`benchmark.json`](benchmark.json) | Benchmark before T-110 | Series query over 30 s, commit p95 above 2 s, large history loss in the peak burst |
| [`endurance-15m-first-attempt.json`](endurance-15m-first-attempt.json) | 15 minutes | Failed on query timeouts counted as errors |
| [`endurance-15m.json`](endurance-15m.json) | 15 minutes before T-110 | 180,462 of 271,008 reports missing from history |
| [`retention-115m.json`](retention-115m.json) | 115 minutes before T-110 | Failed. 1,528,899 of 2,077,227 reports missing from history |
| [`diagnostic-5m-without-series-query.json`](diagnostic-5m-without-series-query.json) | Diagnostic | Loss also occurred without the series query |
| not kept | 15 minutes at `83de679`, after T-110 | Passed with findings. The series query still missed its target |

The history loss was addressed by T-110 (throughput and uncertain coverage) and the series query by T-113 and T-115.

## Short check on the final revision

`dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --smoke` was run on 2026-12-26 at `921522c`. It
ended "passed with findings": no failures, no unexplained loss and every supported phase reached its rate. Short raw
pages were its listed findings. Its 6 s windows check correctness, not latency.

## Commands

Run from the repository root. `scripts/load.ps1` and `scripts/load.sh` pass their options through.

```text
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --self-check
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --smoke
dotnet run --project scripts/load/Moav.Load.csproj -c Release
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 00:15:00
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 02:00:00 --retention-minutes 60
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 08:00:00 --release
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --microbench
```

The benchmark, 15 minute, two-hour and eight-hour runs were made once on a quiet machine and were not repeated while
writing this record. `--smoke` includes the self-check. `--microbench` was not rerun; its earlier results are in
[`microbenchmarks.md`](microbenchmarks.md). Raw output goes to `artifacts/load/`; the JSON files here are copies.

## What exit codes mean

Without `--release`, exit 0 means no unexplained loss, no query error and every supported phase reached its rate (99%).
**It does not mean the targets were met.** Latency misses, short raw pages, disclosed loss and query timeouts are
findings, and the JSON `status` is then `passed-with-findings`. With `--release`, a missed target or any loss under the
supported workload fails the run.

## Process-kill tests

[`Recovery/`](../../../../../tests/Moav.Application.Tests/Recovery/ProcessKillTests.cs) kills a child process at a
signalled point: inside a history batch, just after commit, inside retention and inside first and changed catalog
initialization. It asserts no partial batch or retention step, clean integrity checks, coverage that ends at the last
checkpoint and a successful retry. These tests passed in all three runs of the
[M9 verification](../../../requirements.md#m9-verification). They exercise the SQLite store, not a whole gateway
process, and do not simulate power loss.

## Limits

- One machine, shared by clients, collector and gateway. The gateway child was limited to 4 logical processors and a
  2 GiB heap. The drive type was not verified. No Linux measurement exists.
- Receipt times of lost reports are not stored. Where gap counting stops, the history check lets coverage reach 250 ms
  further, so up to that much loss at a boundary could pass as disclosed.
- A stream that dies and recovers inside one phase is caught only for modes that owe every value, not for `Latest`.
- Commit latency is read by a reader polling every 100 ms, so it can over-state by up to 100 ms.
- Overload comes from confining the gateway, a stalled consumer and query pressure, not from a higher source rate.
