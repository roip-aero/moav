All three T-99 findings are fixed and every verify check passes, but I couldn't reproduce the parity test failure. Nothing is committed.

**Parity failure (`SharedOutcomesAcrossIndependentClients`)**
- The test passed alone and in every full run of the client tests, including all runs after the last code change.
- The H1 behaviour didn't cause it. The test gateway wraps the executor in `InvocationProbe`, which hid provider health, so the new disconnect check never ran in that test.
- I changed the probe to pass health through, so the test now goes through the same check as production. It still passes, and no expected outcome changed.
- My guess is an intermittent timeout under load: 12 s fits the 10 s wait for "terminal REST detail" plus startup. I haven't confirmed that, so it could come back.

**Acceptance criteria**

| Criterion | How it is met |
|---|---|
| **H1:** no execution after the origin disconnects | The dispatcher rechecks connectivity just before calling the provider, using the same rule as admission. A disconnected request fails with the provider-unavailable error; resume, reset, scenario and statistics are still allowed. |
| **M4:** health session and generation checks | Both SDKs reject a bad acknowledgement and ignore events from another generation or session. Events that arrive before the acknowledgement are held (at most 8 generations). |
| **M5:** handle cancellation | A cancellation callback that throws is now observed and logged without blocking disposal. |
| Regression tests fail without the fix | I disabled each fix in turn: the H1 test, the M5 test, and the M4 stale-event tests in both SDKs all failed, then passed once restored. I didn't disable the acknowledgement checks separately. |
| No regressions, three test runs | Application: 593 passed. Client: 422 passed, 2 skipped. Gateway: 348 passed, 2 skipped. `npm test`: 711 passed and 1 skipped (client), 161 passed (demo). Each passed three times. |
| 0 warnings, formatters and linters clean | The three test projects and their dependencies build with 0 warnings. `dotnet format`, `npm run lint` and `npm run format:check` are clean. |
| `Moav.slnx`, `Directory.Packages.props` | Not edited. |

**Limit on H1:** the check happens immediately before the provider call, but it isn't atomic inside the provider. A disconnect in that instant, or during an operation that's already running, isn't caught. Closing that gap needs a change under `providers/**`, which belongs to the parallel task.

**Files changed**
- `src/Moav.Application/Requests/`: `Admission/RequestAdmissionService.cs`, `Execution/RequestDispatcher.Execution.cs`
- `src/Moav.Client/`: `HealthClient.cs`, `Internal/HealthSubscription.cs`, `Internal/HealthWire.cs`
- `packages/client/`: `src/health.ts`, `test/health.test.ts`
- `tests/Moav.Application.Tests/Requests/Execution/`: `ExecutionHarness.cs`, `GateTests.cs`
- `tests/Moav.Client.Tests/`: `HealthTests.cs`, `KestrelGateway.cs`
- `tests/Moav.Gateway.Tests/Requests/Subscriptions/InvocationProbe.cs` (the only new change to a file this round)
