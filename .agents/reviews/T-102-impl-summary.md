T-102 is implemented and left uncommitted in the worktree. All your verify commands pass, and so does `dotnet format --verify-no-changes` for Gateway, Application, Contracts and both test projects.

| Check | Result |
| --- | --- |
| Gateway build (Release) | 0 warnings, 0 errors |
| Gateway tests | 479 passed, 2 expected skips, two full runs in a row |
| Application tests | 600 passed |
| Contracts tests | 101 passed |
| `@moav/client` tests (includes the OpenAPI drift check) | 712 passed, 1 skipped |
| `npm run lint`, `npm run format:check` | pass |

One full gateway run failed partway through, when the instrument table's setup timed out. The likely cause, which I inferred from the code and did not reproduce directly, was the test waiting on a process-wide meter before filling a two-item queue. It now subscribes only when the queue is known to be empty, and both later runs passed.

**By acceptance criterion**
- **Meter export:** all three meters are registered, and an in-memory exporter test sees a measurement from each.
- **Instruments:** the missing ones are added and existing names are unchanged. A table-driven test drives each by name.
- **Source states:** paused, silent, degraded and unavailable are told apart. Source gaps are counted separately from gateway loss.
- **Labels, redaction and rate limits:** labels are checked against a fixed allowlist, and the sentinel string appears in no log, span or tag. Repeated identical failures are logged at most once a minute.
- **Unreachable collector:** with the OTLP endpoint on a closed port, the gateway becomes ready, ingests, answers queries and shuts down within 15 seconds.
- **`/api/v1/system/capabilities`:** returns features and limits. Benchmark advertises no operations, and disabled history advertises no history features. `rest.ts` is regenerated.

**Behaviour to check before merging**
- **Less detail in failure logs:** the failure logs I touched now record only the exception type, with no message or stack trace, so report data can't leak through them. This makes debugging harder.
- **History capability:** it follows the `History:Enabled` setting, so it is still advertised if history is enabled but fails to start.
- **Before the catalog loads:** the capabilities feature list is empty.
- **Test order:** I did not write the tests first; they came after the implementation.

**Files changed**
- **Production:** `Moav.Application` (ingestion and history recorder) and `Moav.Gateway` (`Api`, `Composition`, `Diagnostics`, `Hubs`, `Runtime`).
- **New:** `SystemCapabilities.cs` and `FailureLimiter.cs`.
- **Generated:** `packages/client/src/generated/rest.ts`.
- **Tests:** the new `Telemetry/` folders in the Gateway and Application test projects.

No new projects or packages are needed, so `Moav.slnx` and `Directory.Packages.props` need no changes.
