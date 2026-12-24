Implemented T-48 in `src/Moav.Client/` and `tests/Moav.Client.Tests/`. Changes remain uncommitted.

| Acceptance criterion | Implementation |
|---|---|
| HIS-01, HIS-02, STO-02, API-01 | Cancellable history queries, aggregation, transitions, availability, parent lookup, checkpoint reads and streamed CSV/ZIP exports. Verified against Kestrel without a hub connection and shared fixtures. |
| SUB-01 | Report handles, shared SignalR connection, atomic replacements, snapshot ordering, obsolete-event filtering and gap detection. |
| REC-01 | Independent reconnect restoration with compatibility, session and catalog verification. Removed selections fail explicitly, disposed handles stay closed, and LiveOnly skips snapshots. |
| REC-01, COV-01 | Duration-bounded backfill, fixed recovery boundaries, occurrence checkpoints, overlap deduplication, provenance, lag rechecks and incomplete-recovery reporting. |
| REC-01, resource ceilings | Four concurrent history permits, cooperative waiting, cancellation, disposal and registration cleanup. |

**Verification passed**

- Release builds for both projects with warnings as errors.
- **279 tests passed**, zero failures or skips.
- `dotnet format --verify-no-changes` for both projects.
- `git diff --check`.

Restart, lineage and coverage failure scenarios use controlled synthetic REST responses alongside Kestrel. Recovered batches use batch sequence zero and retain their original observation provenance.

No new projects or NuGet packages are required. `Moav.slnx` and `Directory.Packages.props` remain untouched. No npm work was involved.