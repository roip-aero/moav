Implemented T-33 in 10 new files covering history ports, immutable storage models, raw queries, recovery, coverage, retention, an in-memory adapter and synthetic fixtures.

**Verification**
- Release builds passed with zero warnings or errors.
- All 275 tests passed, including 14 new reusable adapter contract tests.
- Formatting checks passed for both projects.

No new projects or packages are needed. SQLite durability remains for the later adapter task. All changes are uncommitted and confined to the authorized paths.