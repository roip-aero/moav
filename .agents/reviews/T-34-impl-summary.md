Implemented T-34 and resolved both review blockers. Changes remain uncommitted.

| Acceptance criterion | Result |
|---|---|
| STO-01 — SQLite adapter | Implemented `IHistoryStore` with serialized writes, prepared statements, WAL, bounded timeouts, foreign keys and independent readers. |
| STO-01 / OBS-01 — Migrations | Added transactional, versioned schema creation, indexed occurrences, immutable catalogs, lineage, coverage and retention metadata. Verified migration failure preserves existing data. |
| STO-01 — Atomic commits | Reports, children and durable positions commit together. All three failure-injection scenarios passed. |
| OBS-01 — Fidelity and retries | Preserved identities, exact JSON values, timestamps, revisions, availability and flags. Verified idempotent retries and rejection of conflicting references. |
| COV-01 — Durable ordering | Verified restart-safe lineage, durable ordering, recovery, coverage and retention using isolated SQLite files and the shared adapter suite. |

**Verification**
- Both Release builds passed with zero warnings and errors.
- All 296 application tests passed.
- Both `dotnet format --verify-no-changes` checks passed.
- npm checks were inapplicable because no npm files changed.

**Orchestrator integration:** Add `Moav.Infrastructure.Sqlite.csproj` to `Moav.slnx`. `Microsoft.Data.Sqlite` is already centrally declared at version 10.0.16.

Only owned project, storage, migration, writing and test files changed. Neither shared configuration file was modified.