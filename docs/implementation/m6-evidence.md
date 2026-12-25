# M6 exit evidence

The [verification section](requirements.md#m6-verification) lists commands and whole-suite counts. Follow the [clean setup](../development.md#verify-m6-and-consume-local-packages) to reproduce them. All observations use invented data.

## Measured run

| Runtime | Version |
| --- | --- |
| .NET SDK | 10.0.405 |
| .NET runtime | 10.0.16 |
| Node.js | 24.21.0 |
| npm | 11.19.0 |

| Package | Version |
| --- | --- |
| Moav.Contracts | 0.1.0 |
| Moav.Client | 0.1.0 |
| Moav.Provider.Abstractions | 0.1.0 |
| Moav.Provider.Testing | 0.1.0 |
| @moav/client | 0.1.0 |

## SDK results

Both suites passed the following checks. The parity tests share the [versioned cases and wire responses](../../contracts/fixtures/sdk-parity/v1/). The links point to assertions in the test suites that the [gate](../../scripts/verify-m6.mjs) runs. Resource and lifecycle tests use separate controlled transports or local gateways.

| Check | C# | TypeScript | Observed result |
| --- | --- | --- | --- |
| Shared fixtures | [Gateway parity](../../tests/Moav.Client.Tests/SdkParityTests.cs) | [Wire fixtures](../../packages/client/test/sdk-parity-fixtures.test.ts) | Current signal and report responses preserve signed and unsigned 64-bit maxima, exact decimal text and seven fractional timestamp digits. |
| Checked reads | [Features](../../tests/Moav.Client.Tests/SdkFeatureTests.cs) | [Typed reports](../../packages/client/test/typed.test.ts) | The ten shared reads distinguish value, null, absent, unavailable, type mismatch and schema mismatch. Invalid reports fail before typed delivery. |
| Cache | [Features](../../tests/Moav.Client.Tests/SdkFeatureTests.cs) | [Cache](../../packages/client/test/cache.test.ts) | Bounded per-client entries lose freshness on disconnect. Releasing the last owner drops interest. Authoritative reads still use REST. |
| Retry budgets | [Transport](../../tests/Moav.Client.Tests/TransportTests.cs) | [Resources](../../packages/client/test/resources.test.ts) and [REST](../../packages/client/test/rest.test.ts) | Safe transient calls stop at three attempts or earlier at deadline. Retry-After is honored within budget. Initial connection retries have a separate schedule. |
| Cancellation | [Shared connect](../../tests/Moav.Client.Tests/SdkFeatureTests.cs) | [Shared waiters](../../packages/client/test/resources.test.ts) | Cancelling one waiter leaves the shared attempt running for the other waiter. Cancelling backoff prevents another REST attempt. |
| Disposal | [Lifecycle](../../tests/Moav.Client.Tests/LifecycleTests.cs) | [Resources](../../packages/client/test/resources.test.ts) and [REST](../../packages/client/test/rest.test.ts) | Disposal ends owned work. C# checks zero gateway registrations. TypeScript checks repeated disposal, timers and rejected reuse. |
| Backfill snapshot | [Bounded recovery](../../tests/Moav.Client.Tests/SdkParityTests.cs) | [Bounded recovery](../../packages/client/test/sdk-parity-recovery.test.ts) and [handle snapshot](../../packages/client/test/recovery.test.ts) | Both retain the requested snapshot and recover expected latest and last-valid state. This closes the M4 empty snapshot difference. |
| Anonymous ceilings | [Connection limit](../../tests/Moav.Client.Tests/ConnectionLimitTests.cs) | [Connection limit](../../packages/client/test/connection-limit.test.ts) | Both surface typed refusal. [Gateway boundary tests](../../tests/Moav.Gateway.Tests/ResourceCeilingTests.cs) accept 500 signals and 50 reports, reject one above each and refuse connection 31. |

C# exercises the shared cases through a real gateway. TypeScript also uses fixture responses and simulated hub events, so the table compares outcomes across different harnesses. C# uses CancellationToken and asynchronous disposal, TypeScript uses AbortSignal and explicit disposal. The [M5 watch difference](evidence/m5/README.md#coverage-and-limits) remains. Recovery gives no exactly-once guarantee.

## BFF measurements

[Host tests](../../tests/Moav.Examples.Bff.Tests/Hosting/BffTests.cs) use [gateway counters](../../tests/Moav.Examples.Bff.Tests/Hosting/TestGateway.cs). The sharing test checks identity of the keyed SDK client and the link client, one active hub connection and one subscribe invocation. The client column tracks that single configured instance through its host lifetime. Only the two-consumer step directly samples the connection count. Recovery uses a separate host and can replace the transport.

| Phase | SDK clients per gateway | Active live registrations | Assertion |
| --- | ---: | ---: | --- |
| Background only | 1 | 0 | Records appear before any subscribe call. |
| Two equivalent consumers | 1 | 1 | Reversed selection order shares one subscription. Both receive numeric values with units and source time. |
| First released | 1 | 1 | The remaining reader advances by more than one second. |
| Final release | 1 | 0 | Registration count drains to zero. Stored count grows and coverage becomes complete. |
| Restart with one reader | 1 | 1 | Stale status and local reads during outage, then live status, a fresh reading and resumed collection. |

[Collector tests](../../tests/Moav.Examples.Bff.Tests/Records/CollectorTests.cs) inject an IOException before commit at history token 2. The database retains 0 records and checkpoint 0. Retry commits 2 records and checkpoint 2. Overlapping replay adds no duplicates. A replaced lineage exposes incomplete coverage. The host trace test checks the downstream trace parent reaches the gateway and sampled payload values stay out of logs.

## Package and smoke results

| Smoke check | Result |
| --- | --- |
| Metadata corruptions rejected | 38 |
| Missing-artifact isolation | passed |
| Provider conformance consumer | passed |
| .NET example | passed |
| Node.js 24 example | passed |
| Node.js 20 example | not run locally |
| Chromium consumer | passed |
| Two-consumer BFF | passed |

The [packer](../../scripts/pack-m6.mjs) rebuilds in staging, the [metadata self-test](../../scripts/check-package-metadata.mjs) damages copies of the artifacts, and the [isolation suite](../../scripts/m6-package-smoke.mjs) removes each of the five artifacts separately. The [captured step results](evidence/m6/smoke.json) come from the individual probe scripts on 2026-12-25. That run predates the current form of the gate and the example change below, so rerun the gate to confirm both. The metadata count was reported by that work and is not part of the captured file. The [CI M6 job](../../.github/workflows/ci.yml) is configured to run Node 20, but no captured local result includes it.

The [C#](../../examples/dotnet/Moav.Examples.Console/Walkthrough.cs) and [TypeScript](../../examples/typescript/src/walkthrough.ts) examples used to query report history before signal history. A commit between the two queries could return a signal whose parent report was missing, and one full run failed that way. Both examples now query signals first.

## Remaining work

M7 still owes provider health, diagnostics and multi-source isolation. M8 owes the complete investigation and demonstration workflows. M9 owes broader CI and clean-install compatibility coverage, including the runtime and browser matrix, endurance, failure recovery and telemetry distinguishing pause, silence and failure. One trace and sampled logs do not establish complete telemetry coverage.
