Implemented T-42 on `agent/T-42-m3-gate-recording`. Changes remain uncommitted.

### Acceptance criteria

| Finding | Resolution |
|---|---|
| H2 | Admission-aware checkpoints with SQLite crash-and-reopen regression coverage. |
| H5 | SQLite busy and locked errors trigger configured retries, tested with a competing transaction. |
| M1 | Exact pending-reference tracking with REST tests for eviction and rejection. |
| M2 | Bounded shutdown observes late failures, reconciles late commits and defers resource disposal. |
| M3 | Receipt-scoped uncertainty preserves earlier complete and partial coverage. |
| L2 | Configuration validation rejects retention exceeding ten years. |

### Verification

- Release builds for all five affected projects passed with **zero warnings and errors**.
- All three .NET test rounds passed, **477 tests per round**, no skips.
- `dotnet format --verify-no-changes` passed for all five projects.
- npm lint, formatting and all **585 tests** passed.
- OpenAPI drift check passed. No REST contract regeneration was needed.
- `git diff --check` passed.

Ten owned files changed across recording, ingestion, SQLite storage, Gateway runtime, endpoints, configuration and regression tests. `Moav.slnx` and `Directory.Packages.props` remain untouched.

I confirmed pre-fix failures for pending-parent detection and uncertainty during this resumed session. I did not independently reproduce every other regression against the original baseline.