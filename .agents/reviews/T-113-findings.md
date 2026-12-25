APPROVED

### Summary of Review
- **Goal Achieved:** Resolves M9 gate finding H2 by optimizing multi-stream aggregate query performance well below the 2000 ms p95 target (< 2000 ms for 20-series 1-hour aggregate queries).
- **Architecture & Design:**
  - **Reader Pooling (`SqliteHistoryStore`, `Recovery`):** Caches up to 4 idle readers during active recording sessions, avoiding repeated database open and schema parse overhead on paginated reads.
  - **Signal Merging (`SignalMerge`, `Queries`):** Groups requested signals by report payload when querying receipt-time histories (`HistoryClock.Received`), replacing N individual index seeks with single-report range scans combined with case-routed slot projection and a priority queue merge.
  - **Numeric Accumulation (`NumericAccumulator`):** Optimized numeric parsing for numbers with $\le 18$ digits using `long.Parse` and precomputed powers of ten.
- **Testing & Verification:**
  - Added rigorous equivalence tests in `AggregateReadPathTests.cs` comparing SQLite paged aggregate reads against the in-memory reference store across various page sizes, quality policies, and moved signal scenarios.
  - Existing history tests pass unchanged. History loss is 0.
- **Configuration Integrity:** No modifications to `Moav.slnx` or `Directory.Packages.props`.
