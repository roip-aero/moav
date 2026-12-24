Implemented T-75 across the dispatcher, gateway runtime, and regression tests. All six findings have regression coverage.

**Verification passed**
- Release builds for all four projects — 0 warnings, 0 errors.
- Application tests — 582 passed, three consecutive runs.
- Gateway tests — 272 passed, one existing skip, three consecutive runs.
- Formatting checks and `git diff --check` passed.

**Remaining limitation:** Progress and terminal state use separate ledger transactions because the owned files exclude the ledger contract and SQLite implementation. Final progress is serialized and retried before terminal completion.

Only the ten owned files changed. `Moav.slnx` and `Directory.Packages.props` remain untouched. No commit was created.