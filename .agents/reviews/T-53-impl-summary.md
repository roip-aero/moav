T-53 is implemented and left uncommitted in the worktree. All 444 tests in `Moav.Application.Tests` and all 47 architecture tests pass. The Release build of the SQLite project has no warnings, and `dotnet format --verify-no-changes` passes for it and the test project. I skipped the npm checks because nothing there changed. There was no T-53 findings file to address.

**By acceptance criterion**

| Criterion | What covers it |
| --- | --- |
| Separate, versioned `requests.db` (OPS-01) | `SqliteRequestLedger` implements `IRequestLedger`, with unique idempotency keys and indexed queries. It needs no history store, and it refuses newer or foreign files, including `history.db`. |
| Atomic admission (OPS-01) | The request, its execution context and the first event commit in one transaction. Failures injected before commit leave no rows after reopening. |
| 32 concurrent submissions (OPS-01) | Spread across four ledger instances, they give one identity and one Accepted event. Conflicting content can't overwrite it, and existing keys still resolve at full capacity. |
| Revision-checked writes (OPS-02) | Of 8 competing writers, exactly one commits. Events, explicit null results, recovery context and late evidence survive reopening. |
| Queries and paging (OPS-03) | Each filter and combined filters work. Pages stay stable with tied timestamps and new arrivals, and events come back in order without duplicates. |
| Retention (OPS-01, OPS-03) | Controlled-time tests keep terminal data for 24 hours by default and never purge unresolved work. Events and evidence are removed with their request, and `history.db` is left unchanged. |

**Files**
- `src/Moav.Infrastructure.Sqlite/Requests/`: `SqliteRequestLedger.cs` (plus `.Reads`, `.Writes`, `.Rows`), `RequestSchema.cs`, `RequestRetention.cs`
- `tests/Moav.Application.Tests/Requests/Sqlite/`: `LedgerFixture.cs` and the admission, transition, query and retention tests

No new projects or NuGet packages are needed.

**For the tasks that build on this**
- **Purge scheduling:** nothing calls `RequestRetention.PurgeExpiredAsync` yet, so the host has to schedule it. The host also chooses where `requests.db` lives.
- **Bad paging input:** an invalid cursor or a page size outside 1–1000 throws `ArgumentException` or its subclass, so REST should return 400.
- **Stricter than the port:** `Succeeded` requires a result. A result or error on the wrong state throws. Progress is `Forbidden` for operations that don't support it.
- **Late evidence:** `ReadLateEvidenceAsync` exists only on the concrete class, not on the port. The number of entries per request isn't capped.
- **Crash testing:** failures here are injected within the test process. Killing the process mid-write is still for the M5 exit task.
