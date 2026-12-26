# V1 requirements and evidence matrix

Each row groups related decisions into a testable requirement. Question ranges trace the original decisions, including later amendments. Partial evidence applies only to the behavior listed. See [verification](../specification/verification.md) for workloads and [roadmap](roadmap.md) for gates.

## M0 and M1 verification

Local Windows run on 2026-12-23 with .NET SDK 10.0.405 and Node 24.21.0. [Fast verification](../../scripts/verify.ps1) passed with 754 .NET tests, zero skipped, and 499 Vitest tests. Counts below cover whole suites, not individual requirements.

| Suite | Passed |
| --- | ---: |
| [Moav.Architecture.Tests](../../tests/Moav.Architecture.Tests/) | 47 |
| [Moav.Contracts.Tests](../../tests/Moav.Contracts.Tests/) | 86 |
| [Moav.Domain.Tests](../../tests/Moav.Domain.Tests/) | 33 |
| [Moav.Provider.SyntheticUavA.Tests](../../tests/Moav.Provider.SyntheticUavA.Tests/) | 56 |
| [Moav.Application.Tests](../../tests/Moav.Application.Tests/) | 228 |
| [Moav.Gateway.Tests](../../tests/Moav.Gateway.Tests/) | 126 |
| [Moav.Client.Tests](../../tests/Moav.Client.Tests/) | 178 |
| [@moav/client](../../packages/client/test/) | 440 |
| [@moav/demo](../../apps/demo/) | 59 |

Separately, both Edge tests in `live-signal.spec.ts` passed. The [M8 browser suite](m8-evidence.md#workflows) has since replaced that file. The [smoke runs](../development.md#smoke-test-and-trace-evidence) covered PowerShell with both SDKs and Git Bash with Vue included. GitHub Actions CI ([ci.yml](../../.github/workflows/ci.yml)) runs verify on Ubuntu and Windows with Node 20 and 24, plus the smoke test on Ubuntu. Its first run passed every job except verify on Ubuntu with Node 24. That result describes the first run only.

## M2 verification

The [integrated gate](m2-evidence.md#verification-run) passed 951 .NET and 584 Vitest tests with zero failures or skips. See the [M2 exit notes](roadmap.md#m2--domain-rules-and-quality) for scope and limits.

## M3 verification

Local Windows Release verification on 2026-12-24 passed with zero failures or skips. The solution build, format check and tests covered all eight test projects. The [separate load project](../../scripts/history-load/) also built and passed formatting and correctness checks. See [commands, measurement summaries and limits](evidence/m3/README.md). Counts cover whole suites.

| Suite | Passed | Skipped |
| --- | ---: | ---: |
| [Moav.Architecture.Tests](../../tests/Moav.Architecture.Tests/) | 47 | 0 |
| [Moav.Contracts.Tests](../../tests/Moav.Contracts.Tests/) | 87 | 0 |
| [Moav.Domain.Tests](../../tests/Moav.Domain.Tests/) | 34 | 0 |
| [Moav.Provider.SyntheticUavA.Tests](../../tests/Moav.Provider.SyntheticUavA.Tests/) | 56 | 0 |
| [Moav.Provider.Conformance.Tests](../../tests/Moav.Provider.Conformance.Tests/) | 78 | 0 |
| [Moav.Application.Tests](../../tests/Moav.Application.Tests/) | 339 | 0 |
| [Moav.Gateway.Tests](../../tests/Moav.Gateway.Tests/) | 149 | 0 |
| [Moav.Client.Tests](../../tests/Moav.Client.Tests/) | 263 | 0 |
| **.NET total** | **1,053** | **0** |
| [@moav/client](../../packages/client/test/) | 526 | 0 |
| [@moav/demo](../../apps/demo/) | 59 | 0 |
| **Vitest total** | **585** | **0** |

## M4 verification

Local Windows Release run on 2026-12-24. All eight .NET test projects ran by path with zero failures. The two .NET skips and the Vitest skip are [parity runner roles](m4-evidence.md#verification-run). See the [M4 exit record](m4-evidence.md) for commands, parity results and limits. Counts cover whole suites.

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| [Moav.Architecture.Tests](../../tests/Moav.Architecture.Tests/) | 47 | 0 | 0 |
| [Moav.Contracts.Tests](../../tests/Moav.Contracts.Tests/) | 88 | 0 | 0 |
| [Moav.Domain.Tests](../../tests/Moav.Domain.Tests/) | 34 | 0 | 0 |
| [Moav.Provider.SyntheticUavA.Tests](../../tests/Moav.Provider.SyntheticUavA.Tests/) | 56 | 0 | 0 |
| [Moav.Provider.Conformance.Tests](../../tests/Moav.Provider.Conformance.Tests/) | 78 | 0 | 0 |
| [Moav.Application.Tests](../../tests/Moav.Application.Tests/) | 368 | 0 | 0 |
| [Moav.Gateway.Tests](../../tests/Moav.Gateway.Tests/) | 190 | 0 | 1 |
| [Moav.Client.Tests](../../tests/Moav.Client.Tests/) | 300 | 0 | 1 |
| **.NET total** | **1,161** | **0** | **2** |
| [@moav/client](../../packages/client/test/) | 562 | 0 | 1 |
| [@moav/demo](../../apps/demo/) | 59 | 0 | 0 |
| **Vitest total** | **621** | **0** | **1** |

## M5 verification

Local Windows Release run on 2026-12-24 with .NET SDK 10.0.405 and Node 24.21.0. The solution build, format check, tests, npm lint, format check, build and tests passed with zero failures. See the [M5 exit record](evidence/m5/README.md#verification-run) for commands, steps not run and limits. Counts cover whole suites.

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| [Moav.Architecture.Tests](../../tests/Moav.Architecture.Tests/) | 47 | 0 | 0 |
| [Moav.Contracts.Tests](../../tests/Moav.Contracts.Tests/) | 99 | 0 | 0 |
| [Moav.Domain.Tests](../../tests/Moav.Domain.Tests/) | 107 | 0 | 0 |
| [Moav.Provider.SyntheticUavA.Tests](../../tests/Moav.Provider.SyntheticUavA.Tests/) | 74 | 0 | 0 |
| [Moav.Provider.Conformance.Tests](../../tests/Moav.Provider.Conformance.Tests/) | 78 | 0 | 0 |
| [Moav.Application.Tests](../../tests/Moav.Application.Tests/) | 590 | 0 | 0 |
| [Moav.Gateway.Tests](../../tests/Moav.Gateway.Tests/) | 281 | 0 | 2 |
| [Moav.Client.Tests](../../tests/Moav.Client.Tests/) | 314 | 0 | 2 |
| **.NET total** | **1,590** | **0** | **4** |
| [@moav/client](../../packages/client/test/) | 576 | 0 | 1 |
| [@moav/demo](../../apps/demo/) | 59 | 0 | 0 |
| **Vitest total** | **635** | **0** | **1** |

## M6 verification

Local Windows x64 results from 2026-12-25. Runtime and package versions are in the [measured run](m6-evidence.md#measured-run). Node 20 did not run locally. These commands were run from the repository root and produced the counts below.

```sh
dotnet test --solution Moav.slnx -c Release
dotnet format Moav.slnx --verify-no-changes
npm run lint
npm run format:check
npm run build
npm test
```

Each project count was confirmed with `dotnet test --project tests/<name>/<name>.csproj -c Release --no-build`. The [gate](../development.md#verify-m6-and-consume-local-packages) collects the same counts, packs fresh artifacts and runs the probes.

```sh
node scripts/verify-m6.mjs --output artifacts/m6/verification.json
node scripts/verify-m6.mjs --check-evidence docs/implementation/m6-evidence.md --results artifacts/m6/verification.json
```

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Moav.Application.Tests | 592 | 0 | 0 |
| Moav.Architecture.Tests | 113 | 0 | 0 |
| Moav.Client.Tests | 406 | 0 | 2 |
| Moav.Contracts.Tests | 101 | 0 | 0 |
| Moav.Domain.Tests | 107 | 0 | 0 |
| Moav.Examples.Bff.Tests | 67 | 0 | 0 |
| Moav.Gateway.Tests | 313 | 0 | 2 |
| Moav.Provider.Conformance.Tests | 109 | 0 | 0 |
| Moav.Provider.SyntheticUavA.Tests | 74 | 0 | 0 |
| Moav.Simulation.Tests | 87 | 0 | 0 |
| **.NET total** | **1,969** | **0** | **4** |
| @moav/client | 694 | 0 | 1 |
| @moav/demo | 59 | 0 | 0 |
| **Vitest total** | **753** | **0** | **1** |
| Root Node gate tests | 2 | 0 | 0 |
| **npm total** | **755** | **0** | **1** |

Counts include each suite once. Skips are harness entry points for parity, replay and crash children. In an earlier run on the same day, Gateway reported one failure when teardown could not delete requests.db in the request metrics test. The counts above are from later runs without that failure.

OpenAPI drift, lint and formatting passed. The four NuGet packages and @moav/client were all 0.1.0. See [smoke results](m6-evidence.md#package-and-smoke-results) for the package checks and for the run that produced them.

## M7 verification

Local Windows x64 Release run on 2026-12-25 with .NET SDK 10.0.405 and Node 24.21.0. The counts were the same in three consecutive `dotnet test` and `npm test` runs. See the [M7 exit record](evidence/m7/README.md#verification-run) for commands, one earlier load-related failure and limits. Counts cover whole suites.

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Moav.Application.Tests | 593 | 0 | 0 |
| Moav.Architecture.Tests | 113 | 0 | 0 |
| Moav.Client.Tests | 423 | 0 | 2 |
| Moav.Contracts.Tests | 101 | 0 | 0 |
| Moav.Domain.Tests | 107 | 0 | 0 |
| Moav.Examples.Bff.Tests | 68 | 0 | 0 |
| Moav.Gateway.Tests | 348 | 0 | 2 |
| Moav.Provider.Benchmark.Tests | 19 | 0 | 0 |
| Moav.Provider.Conformance.Tests | 147 | 0 | 0 |
| Moav.Provider.GroundStation.Tests | 67 | 0 | 0 |
| Moav.Provider.SyntheticUavA.Tests | 118 | 0 | 0 |
| Moav.Provider.SyntheticUavB.Tests | 64 | 0 | 0 |
| Moav.Simulation.Tests | 90 | 0 | 0 |
| **.NET total** | **2,258** | **0** | **4** |
| @moav/client | 712 | 0 | 1 |
| @moav/demo | 217 | 0 | 0 |
| Root Node gate tests | 2 | 0 | 0 |
| **npm total** | **931** | **0** | **1** |

Skips are harness entry points for parity, replay and crash children.

## M8 verification

Local Windows x64 Release run on 2026-12-25 with Node 24.21.0. Each .NET project count comes from running that project alone. See the [M8 exit record](m8-evidence.md) for commands, steps not run and limits.

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Moav.AppHost.Tests | 4 | 0 | 0 |
| Moav.Application.Tests | 600 | 0 | 0 |
| Moav.Architecture.Tests | 113 | 0 | 0 |
| Moav.Client.Tests | 423 | 0 | 2 |
| Moav.Contracts.Tests | 101 | 0 | 0 |
| Moav.Domain.Tests | 107 | 0 | 0 |
| Moav.Examples.Bff.Tests | 72 | 0 | 0 |
| Moav.Gateway.Tests | 479 | 0 | 2 |
| Moav.Provider.Benchmark.Tests | 19 | 0 | 0 |
| Moav.Provider.Conformance.Tests | 147 | 0 | 0 |
| Moav.Provider.GroundStation.Tests | 67 | 0 | 0 |
| Moav.Provider.SyntheticUavA.Tests | 118 | 0 | 0 |
| Moav.Provider.SyntheticUavB.Tests | 64 | 0 | 0 |
| Moav.Simulation.Tests | 90 | 0 | 0 |
| **.NET total** | **2,404** | **0** | **4** |
| @moav/client | 712 | 0 | 1 |
| @moav/demo | 268 | 0 | 0 |
| Root Node gate tests | 2 | 0 | 0 |
| **npm total** | **982** | **0** | **1** |
| Playwright, `apps/demo` | 30 | 0 | 0 |

The AppHost row is from the solution run. In one of four further runs alone, one of its four tests failed (3 passed, 1 failed). The [exit record](m8-evidence.md#verification-run) describes it. Skips are harness entry points for parity, replay and crash children.

## M9 verification

Local Windows x64 Release run on 2026-12-26 at commit `921522c` with Node 24.21.0. Every count below was the same, with
no failures, in three consecutive runs: each .NET project run alone, then `npm test`. See the
[M9 exit record](evidence/m9/README.md) for commands, coverage, steps not run and limits.

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Moav.AppHost.Tests | 4 | 0 | 0 |
| Moav.Application.Tests | 690 | 0 | 0 |
| Moav.Architecture.Tests | 113 | 0 | 0 |
| Moav.Client.Tests | 604 | 0 | 2 |
| Moav.Contracts.Tests | 101 | 0 | 0 |
| Moav.Domain.Tests | 118 | 0 | 0 |
| Moav.Examples.Bff.Tests | 82 | 0 | 0 |
| Moav.Gateway.Tests | 483 | 0 | 2 |
| Moav.Provider.Benchmark.Tests | 19 | 0 | 0 |
| Moav.Provider.Conformance.Tests | 147 | 0 | 0 |
| Moav.Provider.GroundStation.Tests | 67 | 0 | 0 |
| Moav.Provider.SyntheticUavA.Tests | 118 | 0 | 0 |
| Moav.Provider.SyntheticUavB.Tests | 64 | 0 | 0 |
| Moav.Simulation.Tests | 90 | 0 | 0 |
| **.NET total** | **2,700** | **0** | **4** |
| @moav/client | 712 | 0 | 1 |
| @moav/demo | 269 | 0 | 0 |
| **Vitest total** | **981** | **0** | **1** |
| Root Node gate tests | 2 | 0 | 0 |
| **npm total** | **983** | **0** | **1** |
| Playwright, `apps/demo` (one run) | 32 | 0 | 0 |

Skips are harness entry points for parity, replay and crash children.

## Requirements

| ID | Interview | Required behavior and acceptance evidence | Gate | Status |
| --- | --- | --- | --- | --- |
| SYS-01 | Q1–10 | Shared or dedicated stateful deployment, synthetic-only, no auth. Two clients see the same state | M1–M9 | Partial · M1 [smoke](../development.md#smoke-test-and-trace-evidence) matched one live observation in two SDKs. [Two BFF consumers share one upstream](../../tests/Moav.Examples.Bff.Tests/Hosting/BffTests.cs) and [two clients see the same scenario changes](evidence/m7/README.md#walkthrough). Native and Aspire paths passed. The container and Linux deployment matrix was [not verified on this revision](evidence/m9/README.md#clean-checkout-release-checks) |
| CAT-01 | Q11–15 | Stable namespaced identities, independent entities, explicit fields and fixed array indices verified by fixtures | M2 | M2 passed · [Identifiers, compatibility, explicit extraction, fixed indices, collisions and three-origin isolation](m2-evidence.md#catalog-and-composition) |
| VAL-01 | Q16–19 | Both SDKs preserve logical values, schema constraints and exact numeric strings | M2–M6 | Partial · [Shared wire and typed reads](m6-evidence.md#sdk-results) passed for exact numbers, timestamps, absence and schema mismatches. Full schema conformance remains open |
| OBS-01 | Q20–26 | Source and receipt time, atomic rejection, catalog snapshots and history revisions verified across restart | M3 | M3 passed · [Atomic rejection](m2-evidence.md#anomaly-counts), [retained revisions and restored provenance](evidence/m3/README.md#correctness) and [compatibility checks](../../tests/Moav.Application.Tests/History/Restoration/) |
| OBS-02 | Q27–34 | Absence, null, repeated, late, stale and duplicate fixtures preserve distinct outcomes and semantic identity | M2 | M2 passed · [Quality outcomes, conflicts, freshness boundary, late arrivals and session changes](m2-evidence.md#quality-and-sessions) and [expected versus observed counts](m2-evidence.md#anomaly-counts). Durable restoration remains M3 |
| PRV-01 | Q35–40 | Read-only and operation-capable adapters pass applicable conformance tests after restart selection | M7 | M7 passed · The provider conformance suite passes for [A](../../tests/Moav.Provider.SyntheticUavA.Tests/ConformanceTests.cs), [B](../../tests/Moav.Provider.SyntheticUavB.Tests/GenerationTests.cs), the [station](../../tests/Moav.Provider.GroundStation.Tests/GenerationTests.cs), the read-only [Benchmark provider](../../tests/Moav.Provider.Benchmark.Tests/RateTests.cs) and the [combined adapter](../../tests/Moav.Provider.Conformance.Tests/Composition/ContractTests.cs). [Restart selection with unchanged consumers](evidence/m7/README.md#walkthrough) passed |
| ING-01 | Q41–45 | Saturated bounded queues, ordered updates and snapshot lookups verified under load | M3 | M3 passed · [Bounded queues and ordered snapshots](evidence/m3/README.md#correctness) passed. [Sustained gate](evidence/m3/README.md#sustained-measurements) passed at 2,048 recorder slots. The measured capacity is now the default |
| REL-01 | Q46–52 | Fault storage, restore compatible state, reconnect, drain and replace provider with unchanged consumers | M7–M9 | Partial · [Storage failures and drain](../../tests/Moav.Gateway.Tests/History/Hosting/), [compatible restoration](../../tests/Moav.Application.Tests/History/Restoration/), [process kills](../../tests/Moav.Application.Tests/Recovery/ProcessKillTests.cs), [gateway restart under Aspire](../../tests/Moav.AppHost.Tests/DistributedTests.cs) and [provider replacement](../../apps/demo/e2e/workflows/w6.spec.ts) passed. The [eight-hour run](evidence/m9/performance/README.md) failed one latency target, and the container restart check [predates later changes](evidence/m9/README.md#clean-checkout-release-checks) |
| STO-01 | Q53–57 | Parent and children commit atomically through replaceable storage ports. Measure individual row feasibility | M3 | M3 passed · [Atomic rollback and replay](../../tests/Moav.Application.Tests/History/SqliteWriting/) passed. [SQLite measurements](evidence/m3/README.md#sustained-measurements) passed all four p95 targets and the provisional budget at 2,048 slots |
| STO-02 | Q58–61 | Receipt-time retention, disk pressure, repeated samples and preservation through export verified | M4 | M4 passed · [Receipt cutoff, pressure, tie handling and WAL accounting](../../tests/Moav.Application.Tests/History/Maintenance/), [repeated samples through export](../../tests/Moav.Gateway.Tests/History/Export/) and [SDK export parity](m4-evidence.md#expected-and-actual) passed. M9 [two-hour and eight-hour retention](evidence/m9/performance/README.md#loss-and-resources) held the database near 5 GiB with no lost history |
| HIS-01 | Q62–67 | Multi-stream filters, clocks, cursors and preceding values pass concurrent writes and retention cases | M4 | M4 passed · [Raw pages, clocks, preceding values and concurrent reads](../../tests/Moav.Application.Tests/History/Reading/), [filters and cursors](../../tests/Moav.Gateway.Tests/History/Api/) and [SDK traversal parity](m4-evidence.md#expected-and-actual) passed. M9 [raw pages met their p95 target](evidence/m9/performance/README.md#endurance-targets) when full. Effective-time and source-time aggregates over an hour were not measured |
| HIS-02 | Q68–74 | Preserve peaks, transitions, empty buckets and parent links. Validate CSV and self-contained bundle | M4–M9 | M9 passed locally · [Buckets and transitions](../../tests/Moav.Application.Tests/History/Aggregation/), [CSV and bundle](../../tests/Moav.Gateway.Tests/History/Export/), [SDK parity](m4-evidence.md#expected-and-actual) and the [investigation workflow](../../apps/demo/e2e/workflows/w2.spec.ts) passed. Query latency is tracked under TST-02 |
| API-01 | Q75–81 | REST works offline from hub, ETags, structured errors, versioned OpenAPI and single JSON hub verified | M4 | Partial · [History REST](../../tests/Moav.Gateway.Tests/History/Api/), [ETags](../../tests/Moav.Gateway.Tests/RestApiTests.cs), [OpenAPI drift](../../scripts/verify.ps1), [health routes](../../tests/Moav.Gateway.Tests/Health/HealthTests.cs) and [`/system/capabilities`](../../tests/Moav.Gateway.Tests/Telemetry/CapabilitiesTests.cs) passed. `GET /catalog/revisions/{revision}` and response compression in the [API](../specification/api.md) are not implemented |
| SUB-01 | Q82–89 | Atomic updates, snapshot boundary, mode-specific queues, discontinuities and slow clients tested | M4 | M7 passed · [Snapshot boundary](../../tests/Moav.Application.Tests/LiveSubscriptionTests.cs), [dispatcher races and slow clients](../../tests/Moav.Gateway.Tests/DispatcherRaceTests.cs), [Latest coalescing](../../tests/Moav.Gateway.Tests/Delivery/) and [SDK delivery parity](m4-evidence.md#expected-and-actual) passed for signals and reports. [Request events](evidence/m5/README.md#cross-sdk-parity) passed at M5 and [health events](evidence/m7/README.md#walkthrough) at M7 |
| REC-01 | Q90–96 | Restore valid handles independently, reconcile version and coverage, enforce anonymous ceilings | M4–M6 | Partial · [Lifecycle](../../tests/Moav.Client.Tests/LifecycleTests.cs), [backfill recovery](../../tests/Moav.Client.Tests/BackfillRecoveryTests.cs), [TypeScript recovery](../../packages/client/test/recovery.test.ts), [source and connection loss](../../apps/demo/e2e/workflows/w5.spec.ts) and [resource ceilings](../../tests/Moav.Gateway.Tests/ResourceCeilingTests.cs) passed. The [endurance runs](evidence/m9/performance/README.md) did not disconnect or restart clients, so long-run recovery is unverified |
| OPS-01 | Q97–105 | Registered schema-only operations, target validation and durable idempotent submission under races | M5 | M5 passed · [Target and schema validation](../../tests/Moav.Application.Tests/Requests/Admission/), [durable admission under races](../../tests/Moav.Application.Tests/Requests/Sqlite/AdmissionTests.cs), [process-kill boundaries](evidence/m5/README.md#crash-boundaries) and [SDK parity](evidence/m5/README.md#cross-sdk-parity) passed |
| OPS-02 | Q106–114 | Exercise every terminal path, cancellation races, invalid output and crash recovery | M5 | M5 passed · [Transition and race coverage](evidence/m5/README.md#transition-coverage) and [crash recovery](evidence/m5/README.md#crash-boundaries) passed. M9 measured [branch coverage](evidence/m9/README.md#branch-coverage) |
| OPS-03 | Q115–120 | Filter shared lifecycle events, reconcile REST results and test provider-wide scenario changes | M5–M7 | M7 passed · [Filtered events and REST reconciliation](evidence/m5/README.md#cross-sdk-parity) passed in both SDKs. [Scenario and pause changes seen by two clients](evidence/m7/README.md#walkthrough), in request history and health events, passed |
| SDK-01 | Q121–130 | Language-native parity, explicit connection, .NET DI and browser and Node consumption | M6 | Partial · [C# DI](../../tests/Moav.Client.Tests/SdkFeatureTests.cs), [parity](m6-evidence.md#sdk-results) and [installed Node 24 and browser clients](m6-evidence.md#package-and-smoke-results) passed. Node 20 consumption was not run locally. Health, diagnostics and wider compatibility remain open |
| SDK-02 | Q131–139 | Validate typed reads, bounded caches, retries, independent cancellation and disposal | M6 | M6 verified · [Typed reads, bounded caches, retry budgets, independent cancellation and disposal](m6-evidence.md#sdk-results) passed |
| PKG-01 | Q140–142 | Isolated packages and shared fixtures run through both example suites | M6 | M6 verified · [Five local packages, missing-artifact checks and isolated examples](m6-evidence.md#package-and-smoke-results) passed. The wider M9 release matrix (Linux, Node 20, fresh clone) was [not observed](evidence/m9/README.md#clean-checkout-release-checks) |
| APP-01 | Q143–152 | Direct consumer discovers capabilities, compares entities and drills into parent reports | M8 | M8 passed locally · [Discovery, comparison and drill-down to parent reports](m8-evidence.md#workflows) in browser tests |
| APP-02 | Q153–159 | Generic JSON operations, bounded buffers and seven workflows pass without JSONForms | M8 | Partial · [Generic JSON operations, bounded buffers and the seven workflows](m8-evidence.md#workflows) passed locally without JSONForms. Through the BFF only downstream cancellation was shown, not a saturated consumer |
| BFF-01 | Q160–169 | One long-lived upstream client, two downstream consumers, isolated contracts, storage and recovery | M6–M9 | Partial · [Sharing and independent release](../../tests/Moav.Examples.Bff.Tests/Hosting/BffTests.cs), [own and upstream health](../../tests/Moav.Examples.Bff.Tests/Health/HealthTests.cs), [gateway restart recovery](../../tests/Moav.AppHost.Tests/DistributedTests.cs), [a blocked consumer](../../tests/Moav.Examples.Bff.Tests/Subscriptions/DeliveryTests.cs) and [transactional collection](m6-evidence.md#bff-measurements) passed. The BFF does not surface provider health, and the blocked consumer test used a fake upstream |
| SIM-01 | Q170–178 | Recoverable delivery, seeded generators and controlled reset yield repeatable logical sequences | M7 | M7 passed · [Seeded scheduling and scenarios](../../tests/Moav.Simulation.Tests/), [deterministic A](../../tests/Moav.Provider.SyntheticUavA.Tests/GenerationTests.cs), [replay and session reset](m2-evidence.md#quality-and-sessions) and [recovery after interruption](evidence/m7/README.md#walkthrough) passed |
| SIM-02 | Q179–187 | Compare attempted and emitted counts to observed anomalies. Prove independent implementations | M7 | M7 passed · [Every anomaly row through the gateway](evidence/m7/README.md#anomaly-matrix) with exact counts, using independent A, B and station implementations checked by the [dependency rules](../../tests/Moav.Architecture.Tests/DependencyTests.cs) |
| EXT-01 | Q186 | Isolated transport disabled by default, no dependency in core test run | M10 | Optional |
| DEP-01 | Q188–194 | Native, Aspire and Compose validate equivalent typed settings and reject bad catalogs | M9 | Partial · [Setting precedence](../../tests/Moav.Gateway.Tests/Configuration/PrecedenceTests.cs), [`--validate-config` and bad catalogs](../../tests/Moav.Gateway.Tests/Configuration/ValidateConfigTests.cs), [Aspire](../../tests/Moav.AppHost.Tests/DistributedTests.cs) and [static Compose checks](../../scripts/compose-check.mjs) passed. The [Compose stack](../../scripts/compose-smoke.mjs) was [not run on this revision](evidence/m9/README.md#clean-checkout-release-checks) |
| TEL-01 | Q195–203 | Traces cross BFF and gateway. Counters distinguish pause, silence and failure without payload logging | M6–M9 | M9 passed locally · [One trace across BFF and gateway](../../tests/Moav.AppHost.Tests/DistributedTests.cs), [pause, silence and failure counted apart](../../tests/Moav.Gateway.Tests/Telemetry/SourceActivityTests.cs), [no payloads in logs, spans or labels](../../tests/Moav.Gateway.Tests/Telemetry/RedactionTests.cs), [every meter exported](../../tests/Moav.Gateway.Tests/Telemetry/MetricExportTests.cs) and an [unreachable collector](../../tests/Moav.Gateway.Tests/Telemetry/TelemetryOutageTests.cs) passed |
| ENV-01 | Q204–210 | Loopback exposure, limits, degraded startup, independent health, volumes and safe migration tested | M9 | Partial · [Origin allowlist](../../tests/Moav.Gateway.Tests/Configuration/OriginAllowlistTests.cs), [catalog ceilings](../../tests/Moav.Application.Tests/Catalog/CatalogLimitsTests.cs), [degraded history](../../tests/Moav.Gateway.Tests/History/Hosting/), [BFF health](../../tests/Moav.Examples.Bff.Tests/Health/HealthTests.cs), [migration rollback](../../tests/Moav.Application.Tests/History/SqliteWriting/StorageTests.cs) and [loopback exposure](../../scripts/compose-check.mjs) passed. Container volumes were [not verified on this revision](evidence/m9/README.md#clean-checkout-release-checks) |
| TST-01 | Q211–219 | .NET 10, conformance, fixture parity and Aspire distributed tests run in clean environment | M9 | Partial · .NET 10, [conformance](../../tests/Moav.Provider.Conformance.Tests/), [fixture parity](m2-evidence.md#sdk-fixtures-and-openapi), [Aspire distributed tests](../../tests/Moav.AppHost.Tests/DistributedTests.cs) and the [seven workflows](evidence/m9/README.md#seven-acceptance-workflows) passed locally. A [clean environment run](../../scripts/verify-clean.mjs) and CI results were [not observed](evidence/m9/README.md#clean-checkout-release-checks) |
| TST-02 | Q220–226 | Crash, races, two workload profiles, mixed run and endurance targets backed by measurements | M9 | Partial · [Crash tests](../../tests/Moav.Application.Tests/Recovery/ProcessKillTests.cs), [workload profiles and the mixed run](evidence/m9/performance/README.md#benchmark-matrix-eef9c5b) and [endurance runs](evidence/m9/performance/README.md#endurance-targets) are measured. The eight-hour release run **failed** the series query target and was not repeated after the fix |
| CI-01 | Q227–230 | Enforce boundaries and coverage and verify clean package consumption | M9 | Partial · [Dependency rules](../../tests/Moav.Architecture.Tests/DependencyTests.cs) and [coverage gates](evidence/m9/README.md#branch-coverage) passed locally, and [CI](../../.github/workflows/ci.yml) defines both. [Clean package consumption](../../scripts/verify-clean.mjs) was not run on this revision, no M9 CI result was observed, and public API compatibility checks are missing |
| REP-01 | Q231–241 | Moav project names, dependency graph, workspace and coordinated package metadata checked | M0–M6 | M6 verified · [Dependency rules](../../tests/Moav.Architecture.Tests/DependencyTests.cs), [workspace builds and package metadata](#m6-verification) passed |
| DOC-01 | Q242–250 | Maintain glossary, decision records, staged acceptance criteria and evidence at every exit | M0–M9 | Partial · [M0 and M1](#m0-and-m1-verification), [M2](m2-evidence.md), [M3](evidence/m3/README.md), [M4](m4-evidence.md), [M5](evidence/m5/README.md), [M6](m6-evidence.md), [M7](evidence/m7/README.md), [M8](m8-evidence.md) and [M9](evidence/m9/README.md) recorded. M9 CI and compatibility evidence is still missing |
| COV-01 | Q251–253 | Reconcile coverage, compatible revision history and persisted checkpoints after restart and reset | M4 | M4 passed · [Coverage, gaps and restart](../../tests/Moav.Gateway.Tests/History/Hosting/), [pinned recovery](../../tests/Moav.Gateway.Tests/History/Api/), [restart, expiry and new lineage](../../tests/Moav.Gateway.Tests/History/Integration/M4RecoveryTests.cs) and [SDK parity](m4-evidence.md#restart-and-coverage) passed. M9 [process-kill tests](../../tests/Moav.Application.Tests/Recovery/ProcessKillTests.cs) passed against the SQLite store. Power loss is not simulated |
| ARC-01 | Q254–258 | Optional capabilities, isolation, independent hosting and generic JSON input verified before release | M9 | M9 passed locally · [Optional capabilities, isolation, independent hosting and generic JSON input](evidence/m9/README.md#arc-01) |
| DEMO-01 | Q259–260 and final scope | Two independent synthetic UAV providers and exactly one station operate together. Interrupt B without stopping A or station. Repeat standalone | M7–M8 | M8 passed locally · The Vue application showed [three sources, B's interruption and standalone restarts](m8-evidence.md#workflows) in browser tests, after M7's [walkthrough through both SDKs and the BFF](evidence/m7/README.md#walkthrough). The presenter's [manual script was not rehearsed](m8-evidence.md#not-run) |
