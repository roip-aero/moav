**T-48 is complete.** The F1 timing failure is fixed by pinning history queries to three committed sample timestamps. The filtered test passed 20 consecutive runs.

| Acceptance criterion | Result |
|---|---|
| HIS-01, HIS-02, STO-02, API-01 | Cancellable history APIs, pagination, aggregates, transitions, parent lookup, recovery and streamed CSV/ZIP exports verified without a hub connection. |
| SUB-01 | Signal and report handles share one connection, support atomic updates and detect delivery gaps. |
| REC-01 | Independent reconnect restoration preserves unaffected handles, identifies removed selections and respects disposal and LiveOnly. |
| REC-01, COV-01 | Bounded historical backfill, checkpoint advancement, deduplication, provenance, lag rechecks and incomplete-recovery reporting covered. |
| Resource ceilings | Four concurrent history calls, cooperative waiting, cancellation, stream disposal and registration cleanup verified. |

**Verification**

- Filtered regression test — **20/20 passed**.
- Full Release suite — **282/282 passed in each of three consecutive runs**.
- Both Release builds — zero warnings and errors.
- Both project formatting checks and `git diff --check` passed.

The previous session left `HistoryTests.cs` empty, so I reconstructed its coverage and added explicit parent-error and interrupted-export tests. Restart and lineage scenarios use controlled synthetic REST responses alongside Kestrel.

All changes remain uncommitted within `src/Moav.Client/` and `tests/Moav.Client.Tests/`. No new projects or packages are required. Shared project files remain untouched. No npm work was involved.