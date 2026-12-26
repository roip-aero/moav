# T-115 notes (orchestrator)

After T-113 the 20-series query is fast in short runs but has no headroom over hours. Orchestrator runs on a quiet
machine at eef9c5b (load harness defaults, seed 105), p95 of "20 series over one hour, 500 buckets each":

| Run | Windows | p95 range | Windows over 2000 ms |
| --- | --- | --- | --- |
| 15 min | 3 | under 2000 | 0 |
| 2 h, `--retention-minutes 60` | 24 | 1,512 to 2,161 ms | 12 |
| 8 h, `--release` | 96 | about 1,500 to 2,392 ms | 84 (the only failed target; run FAILED) |

Everything else passed in every window of the 8-hour run: no unexplained loss, admission to commit about 220 ms,
memory 455 to 545 MiB flat, database flat at 5.2 GiB, WAL 137 MiB. So the series query is the last open target.
It degrades once the database reaches steady state (about an hour in), not with total runtime.

Logs: C:/Workspaces/perf-endurance-2h.log, C:/Workspaces/perf-endurance-8h.log.
The T-113 summary (.agents/reviews/T-113-impl-summary.md) describes the current fast path (reader pooling,
per-report signal merge for received-time queries, numeric parsing).

Goal: real headroom, p95 at most 1,200 ms in every window of a 5-minute run on a database at steady state.
A 5-minute run starts from an empty database, so to reproduce steady state add a harness option that pre-seeds
history (for example `--prefill-minutes 60`, writing one hour of the same workload directly before measurement), or
measure the query against a copy of a large database. Make the measurement honest and say how you did it.
Likely levers: pre-aggregated per-minute (or per-bucket-width) rollups maintained by the recorder in the same
transaction and merged with the raw tail; or one SQL statement doing the bucket aggregation in SQLite for all 20
signals instead of materialising rows in managed code. Results must stay identical.
