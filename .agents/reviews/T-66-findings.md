### F1. Request tests share the default ledger file and fail under whole-solution load
After T-56 merged (main 1e65b5f), the gate (`dotnet test --solution Moav.slnx -c Release`) failed 3 Gateway tests, each a 10.8 s timeout with `RequestLedgerUnavailableException` in the log:
- `RequestSubmissionApiTests.SubmissionIsCommittedBeforeItIsAcknowledged`
- `RequestSubscriptionTests.ClientsReceiveOnlyMatchingCommittedRevisions`
- `RequestQueryApiTests.ListAndEventsArePagedByCursor`

The same project passes 3 times out of 3 when run on its own.

**Likely cause:** test hosts use the default relative `Requests:Path` (`requests.db`, from `appsettings.json` and `RequestOptions.cs`). Parallel test hosts then share one SQLite ledger file, and under load the lock contention makes the ledger unavailable. The same may apply to `History:Path` (`moav-history.sqlite`).

**Fix:**
- Every gateway test factory and fixture (Gateway.Tests, Client.Tests, Conformance tests) must give each host its own temporary `Requests:Path`, and `History:Path` where history is enabled, and delete it on dispose.
- Check the ledger's SQLite busy timeout and open/retry handling, so a briefly locked file is not reported as permanently unavailable.
- Add a test that two hosts using the same ledger file don't wrongly report it unavailable, or document why sharing a ledger is unsupported and reject it.

**Prove it:** run `dotnet test --solution Moav.slnx -c Release` 3 times with 0 failures.
