# M7 exit record

Real synthetic UAV A, UAV B and ground station, combined and standalone, with deterministic scenarios, the Benchmark provider and source isolation as consumers see it. All data is invented.

**No benchmark measurement was run.** The Benchmark provider exists and its tests pass. Throughput, latency and endurance targets remain M9.

## Verification run

Local Windows 11 x64 on 2026-12-25 with .NET SDK 10.0.405 and Node 24.21.0. Run from the repository root.

```sh
dotnet build Moav.slnx -c Release
dotnet test --solution Moav.slnx -c Release
dotnet format Moav.slnx --verify-no-changes
npm run lint
npm run format:check
npm run build
npm test
```

`npm ci` was not run for this record. The runs used the already installed dependencies, and M7 exit work changed no package manifest or lockfile. The build had zero warnings. `dotnet test` and `npm test` each passed three consecutive runs with the same counts, listed in the [M7 verification table](../../requirements.md#m7-verification).

One earlier .NET run had one failure: `RequestParityTests.SharedOutcomesAcrossIndependentClients` found three provider invocations where it expects four. One of its cases has a 200 ms request timeout, which can expire before invocation on a loaded machine. The C# walkthrough now runs outside the assembly's parallel collections. The three runs above followed that change. The timeout itself is unchanged.

These results are local. The walkthroughs and anomaly matrix have not run in CI.

## Walkthrough

The [walkthrough](../../../specification/simulation.md#three-source-acceptance-walkthrough) runs against a real Kestrel gateway with history enabled. Clients take origins, entities, streams and operations from discovery and configure no report IDs.

| Consumer | Test | Covers |
| --- | --- | --- |
| C# SDK | [WalkthroughTests](../../../../tests/Moav.Client.Tests/M7/WalkthroughTests.cs) | Combined run and standalone restarts |
| TypeScript SDK | [m7-walkthrough](../../../../packages/client/test/m7-walkthrough.test.ts) | Combined run and standalone restarts |
| Reference BFF | [BffWalkthroughTests](../../../../tests/Moav.Examples.Bff.Tests/M7/BffWalkthroughTests.cs) | Two downstream consumers on one upstream registration, then standalone restarts |

To run one of them

```sh
dotnet test --project tests/Moav.Client.Tests/Moav.Client.Tests.csproj -c Release --filter-class Moav.Client.Tests.M7.WalkthroughTests
dotnet test --project tests/Moav.Examples.Bff.Tests/Moav.Examples.Bff.Tests.csproj -c Release --filter-class Moav.Examples.Bff.Tests.M7.BffWalkthroughTests
npm test --workspace @moav/client -- m7-walkthrough
```

All three passed. Observed outcomes:

- The C# and TypeScript clients each subscribe to the three comparable signals and a report, and each parent reference resolves to its own origin.
- Interrupting B through `b.sim.scenario` leaves A and the station advancing. B's connectivity and freshness change. B's history has no occurrences for the interruption and its observation numbers jump.
- After recovery, snapshot and history agree and no current update is delivered twice.
- A station scenario change affects neither UAV.
- Two clients see the same scenario and pause changes, which appear in request history and health events.
- Cancelling one BFF consumer leaves the other receiving updates.
- After restarting with each standalone provider the same client code sees that provider's catalog and operations. Older history keeps its origin and catalog revision.

## Anomaly matrix

[AnomalyMatrixTests](../../../../tests/Moav.Provider.Conformance.Tests/Gateway/AnomalyMatrixTests.cs) covers every row of the [anomaly tests](../../../specification/simulation.md#anomaly-tests) through real providers, ingestion, current state, recorded history and public diagnostics. Sources are paused and stepped on a manual clock, so counts are exact. All twelve cases passed.

B's counts cover two baseline reports plus the injection. Accepted and rejected are the gateway's counts for the injection.

| Case | B attempted / suppressed / emitted | Accepted / rejected | Required outcome |
| --- | --- | --- | --- |
| Suppress optional field | 3 / 0 / 3 | 1 / 0 | Field is absent and ages to stale, its sibling stays fresh |
| Suppress all production | 5 / 3 / 2 | 0 / 0 | Stale while connected, nothing new recorded |
| Repeat observation ID | 4 / 0 / 4 | 2 / 0 | One duplicate flagged and recorded, freshness not renewed |
| Delay an older observation | 4 / 0 / 4 | 2 / 0 | Late report recorded and flagged, current state not rolled back. Five out-of-order signals |
| Invalid type | 4 / 0 / 4 | 0 / 2 | Whole report rejected with a warning |
| Required field missing | 4 / 0 / 4 | 0 / 2 | Whole report rejected with a warning |
| Schema-permitted null | 3 / 0 / 3 | 1 / 0 | Accepted as null, last valid value kept |
| Unexpected range | 3 / 0 / 3 | 1 / 0 | Accepted and flagged outside the expected range |
| Omit source time | 3 / 0 / 3 | 1 / 0 | Receipt time used and flagged |
| Interrupt one source | 8 / 6 / 2 | 0 / 0 | B reconnecting and stale, A and station connected and fresh, system degraded |
| Burst and slow consumer | 7 / 0 / 7 | 5 / 0 | Queue of two closes with a gap of five lost, latest-value consumer gets the newest |
| Pause versus silence | 5 / 3 / 2 | 0 / 0 | Distinct activity and reason codes |

The [bounded backlog test](../../../../tests/Moav.Provider.Conformance.Tests/Composition/IsolationTests.cs) waits until every producer is blocked on a full queue, advances 100 more periods without growth, drains in order and confirms that production resumes.

## Gate findings

The M7 gate review listed eleven findings. H1 to H4, M1 to M5 and L1 were fixed by the two earlier gate-fix changes. H5 (source-isolation walkthrough), H6 (anomaly outcomes at the gateway) and M6 (backlog test could pass without backpressure) are addressed by the tests above. None of these tests exposed a product defect, and M7 exit work changed no product code.

## Seeds and datasets

| Use | Seed and pace |
| --- | --- |
| Combined walkthroughs | `Provider:Seed=17` (A 17, B 18, station scripted), `Provider:IntervalMs=200`, real time |
| Standalone restarts | `Provider:Seed=17`, `Provider:IntervalMs=200`. A uses `Provider:Dataset=Simulation` |
| Anomaly matrix | `Provider:Seed=17`, manual clock |

| Source | Catalog revision | Source revision |
| --- | --- | --- |
| `demo.uav-a` simulation | `demo-a-sim-r1` | `a-sim-r1` |
| `demo.uav-b` | `demo-b-r1` | `demo-b-r1` |
| `demo.station` | `demo-station-r1` | `demo-station-r1` |

The combined catalog has its own derived revision.

## Limits

- Runs were on Windows with Node 24. Node 20 and Linux were not run locally.
- The walkthroughs run on real time and wait up to a bounded guard. They are not timing measurements.
- A gap for an interrupted B is missing source occurrences in history and a jump in observation numbers. It is not recorder loss.
- Real sources use distinct occurrence ID formats, so coinciding local IDs are not exercised by the walkthroughs. The conformance [ingestion tests](../../../../tests/Moav.Provider.Conformance.Tests/Integration/IngestionTests.cs) use coinciding IDs from fake sources for current state, not for parent lookup.
- The missing-required-field case makes an optional B field required through a replacement catalog and runs B alone.
- Stepping a paused source under a standing clock gives source times ahead of that clock. The matrix advances the clock before stepping.
- Endurance, benchmarks, deployment and the Vue demonstration are not covered.
