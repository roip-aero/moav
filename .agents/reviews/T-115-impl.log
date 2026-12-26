The baseline run is still going: it writes the 60-minute prefill first, then measures for 5 minutes. I'll continue when it reports completion, then profile a database of the same shape.

The "before" run has restarted. The prefill takes about 15 minutes, then comes startup and the 5-minute window. I'm keeping the machine otherwise idle so nothing distorts the numbers.

Fixed a build error from my toggle and restarted the "before" run; I'll pick up when it finishes.

While the profiling database seeds, one design point to settle before choosing a fix. The query has to reproduce first, last, min and max observations with their full identity, inside 7.2 s buckets that start at an arbitrary instant. That rules out per-minute rollups: they're coarser than a bucket. I'll decide between cheaper reads and caching decoded rows once the profile shows whether the time goes to SQLite page reads or to managed code.

Baseline memory for comparison: peak working set 634 MB, WAL 170 MB, database 5.4 GB. Waiting for the "after" run.

The final 5-minute measurement is still running (60-minute prefill, then about 3 minutes of startup, then the measured window). It will tell me whether lost history is now 0 while the 20-series query stays fast, and I'll report the before and after numbers when it completes.

The 20-series one-hour query now has **p95 532 ms at steady state** (target ≤ 1,200 ms, down from 3,487 ms), with history lost 0. The catch: the speed comes from an in-memory cache, so **the first query for a selection is still about 2 s**. Nothing is committed.

**5-minute run on a prefilled 5.1 GiB database, p95 in ms**

| Row | Target | Before | After |
|---|---|---|---|
| 20 series, one hour, 500 buckets | ≤ 1,200 | **3,487** | **532** (max 2,010) |
| Admission to commit | < 2,000 | 1,727 | 844 |
| History lost | 0 | **1,370** | **0** |
| Raw page of 10,000 | < 500 | 99 (incomplete) | 108 (incomplete) |
| Current query | < 100 | 17 | 13 |
| Parent lookup | < 200 | 20 | 31 |
| Admission to SDK receipt | < 250 | 111 | 111 |
| Peak working set | not materially higher | 634 MB | 570 MB |
| WAL at end of window | not materially higher | 161 MiB | 99 MiB |

"Incomplete" means a few raw pages held fewer than 10,000 rows, before and after alike.

The exact commands, run from the worktree (`<dir>` is any work directory with several GB free):
```
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 00:05:00 --prefill-minutes 60 --work-dir <dir> --output <file>.json
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --smoke
```
"Before" used the same prefill harness with the old query code.

**By acceptance criterion**
- **Latency:** met in the run's single window. I did not run the 2-hour or 8-hour endurance runs.
- **No regressions:** all targets pass or match the baseline, and smoke mode passes.
- **Identical results:** existing tests pass unchanged. New tests compare the cache and the integer averaging with the reference results, including retention cutting a bucket, late rows, gaps, unknown coverage and a full cache.
- **Schema:** no change or migration.
- **Projects and packages:** none to add. `Moav.slnx`, `Directory.Packages.props` and `HistoryEndpoints.cs` are untouched.
- **Checks:** application tests pass 690 of 690, gateway tests 483 with 2 skipped, and formatting is clean. There was no npm work and no findings file.

**What changed**
- **Query cache:** rows a long query has already read are kept in memory and checked against the database on each use. It only covers ranges of 10 minutes or more, while recording, up to 500,000 observations.
- **Averaging:** integer values are now summed directly instead of through text parsing.
- **Retention:** this fixes the lost history. After a restart, the backlog purge held the writer until the recorder's queue overflowed. It now pauses between batches, so a catch-up takes about twice as long.
- **Harness:** `--prefill-minutes` writes the full workload with retention running, and is described in the usage text. Prefilled runs also allow longer for startup.

**Before you accept this**
- **First queries are not faster:** a new selection, the first query after a restart, or selections that push each other out of the cache still read from the database. If every query must be fast, this needs a different storage layout.
- **Not quite a full hour:** the gateway took about 3 minutes to start on the prefilled database. Nothing is received in that time, so the queried hour held about 5% less data than true steady state.
- **Slow restarts:** that 3-minute startup is existing behaviour (it rebuilds current state from all retained history). It may deserve its own task.

My profiling database (about 5 GB) is still at `C:\Users\Research\AppData\Local\Temp\claude\s\983079747936\scratchpad\prof.db` and can be deleted.
