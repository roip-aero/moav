### B1. README sustained figures do not match the checked-in sustained.json
`docs/implementation/evidence/m3/README.md:53-66`: the verify run rewrote `sustained.json` after the README was written. The metrics now disagree. Commit p95 is 640.94 in the README but 688.02 in the JSON, max recorder queue is 120 against 540, and max lag is 610 ms against 2,210 ms. Elapsed time, offered rate, the sample columns and the byte totals are also stale.
**Fix:** verification must never write to the evidence path. Change the load tool's default output, and the verify command, to an ignored location, `artifacts/history-load/` (add it to `.gitignore`). Then regenerate the README figures from the evidence that is checked in.

### B2. Raw load output is too large to commit (8.7 MB)
`catalog-cache.json`, `final.json`, `optimized.json` and `sustained.json` are each 1.4 to 2.5 MB of raw samples. They bloat the repo and break review tooling.
**Fix:** commit only compact summaries, under 100 KB per file: the parameters, the machine, percentiles, maxima, pass/fail per target and a downsampled time series (60 points at most). Raw samples go to `artifacts/history-load/` (ignored). Keep the README consistent with the summaries.

### B3. The sustained gate never checks the offered or admitted rate
`scripts/history-load/Program.cs:~295`: a producer that falls behind still passes.
**Fix:** fail the run unless the admitted rate is at least 99% of the target, for example `seconds * 300 / elapsed >= 297`, and report that rate in the summary.

### B4. The default recorder capacity loses reports at the target load
The gateway defaults to 1,024 recorder slots, which lost 136 reports at the target load. M3 passes only at 2,048 slots.
**Fix:** make 2,048 the gateway default (HistoryOptions / IngestionOptions defaults and appsettings), keeping validation intact, and update any tests that assert the old default. Re-measure with that default, or state in the README that the default was measured.

### N1. Unmeasured query paths are not disclosed (README limits)
Only receipt-time reads without previous values use the new merge and are measured. Source and effective clocks (Source is the default), `IncludePrevious` and report queries are not measured.
**Fix:** say so under the README limits and in the roadmap exit notes.

### N2. A history budget below the WAL size would trim all history
`SqliteHistoryStore.cs:~82`: the persistent connection keeps the WAL (about 78 MB) between batches, and maintenance counts it against the budget.
**Fix:** reject a `BudgetBytes` below a safe minimum, such as 256 MiB, in options validation, with a test. Or exclude the WAL from the budget arithmetic, with a test.
