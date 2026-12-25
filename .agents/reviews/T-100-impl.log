T-100 is implemented, but **one required check did not run**: `node scripts/stress-flaky.mjs --runs 10`. Running `node` needs an approval I can't get in this session, so there is no 30-of-30 result, and the script itself has only passed lint and format. Please run it before merging.

**By criterion**

1. **Shutdown timing:** the `ScriptedProviderTests` class now runs with parallelization disabled. The 3 s bound, 15 s deadline and three iterations are unchanged. I did not profile for a product delay, and these tests are not yet proven under CPU load.

2. **Request parity:** the test now does its own startup and builds its clients with 2-minute timeouts, so the 90 s guard comes first. C# and TypeScript both pass with the shared `parity.json`, and the status and invocation-count assertions are unchanged.
   - The timeout case is now 15 s instead of 200 ms. That makes a timeout before the provider is invoked very unlikely, not impossible.
   - The cancel job now lasts 100 s instead of 10 s, and the other cases have explicit 120 s deadlines. Each run takes longer.
   - SignalR's own internal timeouts still apply; I did not check or change them.
   - The TypeScript test's gateway helper keeps its 90 s startup limit, and the C# process it launches keeps a 60 s one. Both are in files I don't own.

3. **Metrics teardown:** during shutdown the gateway now waits for running ledger calls to finish, then refuses new ones. A new test, `LedgerReleaseTests`, checks that the directory deletes immediately after host disposal, and it fails without the fix.
   - I did not reproduce the original flake, so the cause is inferred. The ledger already had connection pooling off.
   - **Exception:** if a handler ignored cancellation and was abandoned, new calls are still allowed so its late result can be recorded. An existing test requires this.

4. **No weakening:** no test was skipped, retried or deleted, and no assertion was weakened. The existing delete retry in `LedgerDirectory` is still there for killed gateway processes.

5. **Stress script:** written, not run. It counts the two shutdown methods as one test, which gives the 30 total.

6. **Shared files:** `Moav.slnx` and `Directory.Packages.props` are untouched, and no new projects or packages are needed.

**Test results**

| Check | Result |
|---|---|
| Build of both test projects (Release) | 0 warnings, 0 errors |
| Gateway tests | 367 passed, 2 skipped by design |
| Client tests | 423 passed, 2 skipped by design |
| `dotnet format --verify-no-changes` (gateway and both test projects) | clean |
| `npm run lint`, `npm run format:check` | clean |
| `npm test` | passed (client 712 passed, 1 skipped; demo 217 passed) |

The final gateway and client runs ran at the same time and both passed.

**Files changed** (nothing committed)
- `src/Moav.Gateway/Runtime/`: `GatewayLedger.cs`, `RequestRuntime.cs`, `ProviderHostedService.cs`
- `tests/Moav.Gateway.Tests/`: `ScriptedProviderTests.cs`, `Requests/Hosting/RequestHostFactory.cs`, `Requests/Hosting/LedgerReleaseTests.cs` (new)
- `tests/Moav.Client.Tests/Requests/Parity/RequestParityTests.cs`
- `packages/client/test/requests-parity.test.ts`
- `scripts/requests/parity.json`
- `scripts/stress-flaky.mjs` (new)
