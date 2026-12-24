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

Separately, both [Edge tests](../../apps/demo/e2e/live-signal.spec.ts) passed. The [smoke runs](../development.md#smoke-test-and-trace-evidence) covered PowerShell with both SDKs and Git Bash with Vue included. GitHub Actions CI ([ci.yml](../../.github/workflows/ci.yml)) runs verify on Ubuntu and Windows with Node 20 and 24, plus the smoke test on Ubuntu. Its first run passed every job except verify on Ubuntu with Node 24. That result describes the first run only.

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

## Requirements

| ID | Interview | Required behavior and acceptance evidence | Gate | Status |
| --- | --- | --- | --- | --- |
| SYS-01 | Q1–10 | Shared or dedicated stateful deployment, synthetic-only, no auth. Two clients see the same state | M1–M9 | M1 [smoke](../development.md#smoke-test-and-trace-evidence) matched one live observation in two SDKs. Deployment matrix pending |
| CAT-01 | Q11–15 | Stable namespaced identities, independent entities, explicit fields and fixed array indices verified by fixtures | M2 | M2 passed · [Identifiers, compatibility, explicit extraction, fixed indices, collisions and three-origin isolation](m2-evidence.md#catalog-and-composition) |
| VAL-01 | Q16–19 | Both SDKs preserve logical values, schema constraints and exact numeric strings | M2–M6 | Partial · [Shared logical values, quality fixtures and generated REST types](m2-evidence.md#sdk-fixtures-and-openapi) passed. Full SDK conformance remains open |
| OBS-01 | Q20–26 | Source and receipt time, atomic rejection, catalog snapshots and history revisions verified across restart | M3 | M3 passed · [Atomic rejection](m2-evidence.md#anomaly-counts), [retained revisions and restored provenance](evidence/m3/README.md#correctness) and [compatibility checks](../../tests/Moav.Application.Tests/History/Restoration/) |
| OBS-02 | Q27–34 | Absence, null, repeated, late, stale and duplicate fixtures preserve distinct outcomes and semantic identity | M2 | M2 passed · [Quality outcomes, conflicts, freshness boundary, late arrivals and session changes](m2-evidence.md#quality-and-sessions) and [expected versus observed counts](m2-evidence.md#anomaly-counts). Durable restoration remains M3 |
| PRV-01 | Q35–40 | Read-only and operation-capable adapters pass applicable conformance tests after restart selection | M7 | Partial · [Standalone lifecycle and fake composition](m2-evidence.md#catalog-and-composition) passed. Operation-capable adapters and startup selection pending |
| ING-01 | Q41–45 | Saturated bounded queues, ordered updates and snapshot lookups verified under load | M3 | M3 passed · [Bounded queues and ordered snapshots](evidence/m3/README.md#correctness) passed. [Sustained gate](evidence/m3/README.md#sustained-measurements) passed at 2,048 recorder slots. The measured capacity is now the default |
| REL-01 | Q46–52 | Fault storage, restore compatible state, reconnect, drain and replace provider with unchanged consumers | M7–M9 | Partial · [Storage failures, degraded operation and drain](../../tests/Moav.Gateway.Tests/History/Hosting/) and [compatible restoration](../../tests/Moav.Application.Tests/History/Restoration/) passed. Reconnect, provider replacement and endurance remain open |
| STO-01 | Q53–57 | Parent and children commit atomically through replaceable storage ports. Measure individual row feasibility | M3 | M3 passed · [Atomic rollback and replay](../../tests/Moav.Application.Tests/History/SqliteWriting/) passed. [SQLite measurements](evidence/m3/README.md#sustained-measurements) passed all four p95 targets and the provisional budget at 2,048 slots |
| STO-02 | Q58–61 | Receipt-time retention, disk pressure, repeated samples and preservation through export verified | M4 | M4 passed · [Receipt cutoff, pressure, tie handling and WAL accounting](../../tests/Moav.Application.Tests/History/Maintenance/), [repeated samples through export](../../tests/Moav.Gateway.Tests/History/Export/) and [SDK export parity](m4-evidence.md#expected-and-actual) passed. Two-hour retention and endurance remain M9 |
| HIS-01 | Q62–67 | Multi-stream filters, clocks, cursors and preceding values pass concurrent writes and retention cases | M4 | M4 passed · [Raw pages, clocks, preceding values and concurrent reads](../../tests/Moav.Application.Tests/History/Reading/), [filters and cursors](../../tests/Moav.Gateway.Tests/History/Api/) and [SDK traversal parity](m4-evidence.md#expected-and-actual) passed. Query benchmarks remain M9 |
| HIS-02 | Q68–74 | Preserve peaks, transitions, empty buckets and parent links. Validate CSV and self-contained bundle | M4–M9 | M4 passed · [Buckets and transitions](../../tests/Moav.Application.Tests/History/Aggregation/), [CSV and bundle](../../tests/Moav.Gateway.Tests/History/Export/) and [SDK parity](m4-evidence.md#expected-and-actual) passed. M8 investigation workflows and M9 measurements remain |
| API-01 | Q75–81 | REST works offline from hub, ETags, structured errors, versioned OpenAPI and single JSON hub verified | M4 | Partial · [History REST, parent lookup, recovery and cancellation](../../tests/Moav.Gateway.Tests/History/Api/) [catalog ETags](../../tests/Moav.Gateway.Tests/RestApiTests.cs), [OpenAPI drift](m2-evidence.md#sdk-fixtures-and-openapi) and [SDK parity](m4-evidence.md#expected-and-actual) passed. System capabilities, provider, health and diagnostics routes are [not implemented](m4-evidence.md#left-to-later-milestones) |
| SUB-01 | Q82–89 | Atomic updates, snapshot boundary, mode-specific queues, discontinuities and slow clients tested | M4 | M4 passed for signals and reports · [Snapshot boundary](../../tests/Moav.Application.Tests/LiveSubscriptionTests.cs), [dispatcher races and slow clients](../../tests/Moav.Gateway.Tests/DispatcherRaceTests.cs), [Latest coalescing](../../tests/Moav.Gateway.Tests/Delivery/) and [SDK delivery parity](m4-evidence.md#expected-and-actual) passed. Request and health events remain M5 and M7 |
| REC-01 | Q90–96 | Restore valid handles independently, reconcile version and coverage, enforce anonymous ceilings | M4–M6 | Partial · [Lifecycle tests](../../tests/Moav.Client.Tests/LifecycleTests.cs) and [SDK reconnect and checkpoint parity](m4-evidence.md#expected-and-actual) passed, including automatic handle restoration. [Snapshot after backfill differs](m4-evidence.md#sdk-differences) between SDKs. Anonymous ceilings remain M6 |
| OPS-01 | Q97–105 | Registered schema-only operations, target validation and durable idempotent submission under races | M5 | M5 passed · [Target and schema validation](../../tests/Moav.Application.Tests/Requests/Admission/), [durable admission under races](../../tests/Moav.Application.Tests/Requests/Sqlite/AdmissionTests.cs), [process-kill boundaries](evidence/m5/README.md#crash-boundaries) and [SDK parity](evidence/m5/README.md#cross-sdk-parity) passed |
| OPS-02 | Q106–114 | Exercise every terminal path, cancellation races, invalid output and crash recovery | M5 | M5 passed · [Transition and race coverage](evidence/m5/README.md#transition-coverage) and [crash recovery](evidence/m5/README.md#crash-boundaries) passed. Branch coverage is unmeasured |
| OPS-03 | Q115–120 | Filter shared lifecycle events, reconcile REST results and test provider-wide scenario changes | M5–M7 | Partial · [Filtered events and REST reconciliation](evidence/m5/README.md#cross-sdk-parity) passed in both SDKs. Provider-wide scenario changes remain M7 |
| SDK-01 | Q121–130 | Language-native parity, explicit connection, .NET DI and browser and Node consumption | M6 | M1 · [C#](../../tests/Moav.Client.Tests/) and [Node](../../packages/client/test/integration.test.ts) use real Kestrel. Browser smoke passed. Full parity pending |
| SDK-02 | Q131–139 | Validate typed reads, bounded caches, retries, independent cancellation and disposal | M6 | Partial · Handle and client disposal tested in both SDKs. C# checks gateway registrations. Broader recovery pending |
| PKG-01 | Q140–142 | Isolated packages and shared fixtures run through both example suites | M6 | Planned |
| APP-01 | Q143–152 | Direct consumer discovers capabilities, compares entities and drills into parent reports | M8 | Partial · [Edge tests](../../apps/demo/e2e/live-signal.spec.ts) cover discovery, live values and disconnect. Comparison and drill-down pending |
| APP-02 | Q153–159 | Generic JSON operations, bounded buffers and seven workflows pass without JSONForms | M8 | Planned |
| BFF-01 | Q160–169 | One long-lived upstream client, two downstream consumers, isolated contracts, storage and recovery | M6–M9 | Planned |
| SIM-01 | Q170–178 | Recoverable delivery, seeded generators and controlled reset yield repeatable logical sequences | M7 | Partial · [Deterministic A](../../tests/Moav.Provider.SyntheticUavA.Tests/GenerationTests.cs), [replay and session reset](m2-evidence.md#quality-and-sessions) tested. Scenario controls and recoverable delivery pending |
| SIM-02 | Q179–187 | Compare attempted and emitted counts to observed anomalies. Prove independent implementations | M7 | Partial · [Scripted counts](m2-evidence.md#anomaly-counts) matched in standalone and combined tests. Independent B and station implementations pending |
| EXT-01 | Q186 | Isolated transport disabled by default, no dependency in core test run | M10 | Optional |
| DEP-01 | Q188–194 | Native, Aspire and Compose validate equivalent typed settings and reject bad catalogs | M9 | Partial · [Native and Aspire](../development.md#run-the-demo) exercised locally. Compose pending |
| TEL-01 | Q195–203 | Traces cross BFF and gateway. Counters distinguish pause, silence and failure without payload logging | M6–M9 | Partial · [Server Activity captured](../development.md#smoke-test-and-trace-evidence). BFF propagation and counter scenarios pending |
| ENV-01 | Q204–210 | Loopback exposure, limits, degraded startup, independent health, volumes and safe migration tested | M9 | Partial · [Host readiness and unavailable storage](../../tests/Moav.Gateway.Tests/History/Hosting/) and [unsupported schema and migration rollback](../../tests/Moav.Application.Tests/History/SqliteWriting/StorageTests.cs) passed. Volumes and deployment verification remain M9 |
| TST-01 | Q211–219 | .NET 10, conformance, fixture parity and Aspire distributed tests run in clean environment | M9 | Partial · [M2 verification](m2-evidence.md#verification-run) and [SDK fixture parity](m2-evidence.md#sdk-fixtures-and-openapi) passed. Aspire distributed tests and clean installation matrix pending |
| TST-02 | Q220–226 | Crash, races, two workload profiles, mixed run and endurance targets backed by measurements | M9 | Planned |
| CI-01 | Q227–230 | Enforce boundaries and coverage and verify clean package consumption | M9 | Partial · Local dependency checks pass. CI, coverage gates and isolated installs pending |
| REP-01 | Q231–241 | Moav project names, dependency graph, workspace and coordinated package metadata checked | M0–M6 | M0 · [Dependency rules](../../tests/Moav.Architecture.Tests/DependencyTests.cs) and workspace build passed. Packaging due M6 |
| DOC-01 | Q242–250 | Maintain glossary, decision records, staged acceptance criteria and evidence at every exit | M0–M9 | [M0 and M1](#m0-and-m1-verification), [M2](m2-evidence.md), [M3 measurements and limitations](evidence/m3/README.md), [M4](m4-evidence.md) and [M5](evidence/m5/README.md) recorded. Continue at every exit |
| COV-01 | Q251–253 | Reconcile coverage, compatible revision history and persisted checkpoints after restart and reset | M4 | M4 passed · [Coverage, gaps and restart](../../tests/Moav.Gateway.Tests/History/Hosting/), [pinned recovery](../../tests/Moav.Gateway.Tests/History/Api/), [restart, expiry and new lineage](../../tests/Moav.Gateway.Tests/History/Integration/M4RecoveryTests.cs) and [SDK parity](m4-evidence.md#restart-and-coverage) passed. Crash behavior is simulated, process-kill tests remain M9 |
| ARC-01 | Q254–258 | Optional capabilities, isolation, independent hosting and generic JSON input verified before release | M9 | Planned |
| DEMO-01 | Q259–260 and final scope | Two independent synthetic UAV providers and exactly one station operate together. Interrupt B without stopping A or station. Repeat standalone | M7–M8 | Partial · [Three fake origins and isolated B interruption](../../tests/Moav.Provider.Conformance.Tests/Integration/IngestionTests.cs) passed. Actual B, station, combined startup and walkthrough pending |
