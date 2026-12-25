APPROVED

### Review Summary for Task T-100

All acceptance criteria for removing the three known load flakes (shutdown timing, request parity, and request metrics) have been thoroughly met:

1. **Shutdown Timing (`ScriptedProviderTests`)**:
   - Placed in an xUnit collection (`ShutdownTimingGroup`) with `DisableParallelization = true`.
   - Preserves 3-second bounds, 15-second deadlines, and 3 iterations without weakening assertions.

2. **Request Parity (`RequestParityTests.SharedOutcomesAcrossIndependentClients`)**:
   - Updated `scripts/requests/parity.json` timeout case to `timeoutMs: 15000` (with 20 steps of 5000ms), ensuring the provider is invoked before timing out (asserting 3 invocations and `TimedOut` status).
   - Eliminated speed-dependent timeouts by introducing generous guards (`BeyondGuard` / 90s / 120s timeouts) in both C# and TypeScript clients.

3. **Request Metrics (`RequestSubscriptionTests` / Ledger Disposal)**:
   - Implemented ledger draining (`GatewayLedger.DrainAsync`, `RequestRuntime.ReleaseLedgerAsync`, and `ProviderHostedService`) ensuring all SQLite handles are released upon host shutdown.
   - Added `LedgerReleaseTests` verifying that `requests.db` / `LedgerDirectory` can be deleted immediately after host disposal without file-lock contention.

4. **Stress Harness (`scripts/stress-flaky.mjs`)**:
   - Created a robust stress script accepting `--runs N` that saturates all CPU cores, runs the three target tests repeatedly, reports pass/fail tallies, cleans up child/load processes on exit, and exits nonzero on failure.

5. **Integrity & Constraints**:
   - No tests were skipped, automatically retried, or deleted.
   - `Moav.slnx` and `Directory.Packages.props` were untouched.
