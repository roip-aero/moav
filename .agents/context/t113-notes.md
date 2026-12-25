# T-113 notes (orchestrator)

Post-T-110 15-minute run on main (83de679), quiet machine, `--duration 00:15:00`, seed 105:
all targets pass and history loss is 0, except:

```
FAIL p95 9982.4 ms (< 2000) n=25 20 series over one hour, 500 buckets each   (window 1, db 485 MiB)
FAIL p95 10252.6 ms (< 2000) n=25 ...                                          (window 2, db 902 MiB)
FAIL p95 10695.1 ms (< 2000) n=24 ...                                          (window 3, db 1322 MiB)
```

Other rows for reference (p95): current query 5-16 ms, raw page 151-177 ms, parent lookup 54-60 ms,
admission->commit 216 ms. Those must not regress.

The query grows with database size, so the plan probably scans more rows than the hour asked for, or
decodes every observation in managed code to bucket it. Profile first (EXPLAIN QUERY PLAN on the series
SQL in src/Moav.Infrastructure.Sqlite/Storage/Queries.cs; see scripts/load/Queries.cs for the exact
request the harness sends). Options in rough order of preference: correct covering index on
(signal, time); aggregate in SQL (min/max/avg/count per bucket via integer bucket expression) instead of
materialising rows; fetch the 20 signals in one statement; pre-aggregated per-minute rollups maintained by
the recorder if still needed. Results must stay identical (quality, gaps, unknown coverage, receipts).

How to measure: `dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 00:05:00`
(about 6 minutes; the series row is printed per window). The exit code is 0 even when a row FAILs,
so read the row. Put the before/after numbers in your summary.
