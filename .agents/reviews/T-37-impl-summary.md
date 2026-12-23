Implemented T-37 across six new files in the owned maintenance, coverage, and test directories.

- Added receipt-time retention, cancellable minute checks, disk accounting, and pressure-driven cleanup.
- Added scoped coverage, restart gap detection, and atomic retention rollback tests.
- Release builds passed with zero warnings. All **315 tests passed**, and all three format checks passed.

**Integration note:** The enhanced behavior uses `IHistoryMaintenance` and `IHistoryCoverage`. Existing concrete methods outside the permitted directories remain unchanged.

No new projects or packages are required. No commits were made.