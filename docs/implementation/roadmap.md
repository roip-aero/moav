# Implementation roadmap

**Status** · M0 to M8 are implemented. M9 is implemented but [not fully met](#m9--hardening-and-release), and V1 is not ready for release. [GitHub Actions](../../.github/workflows/ci.yml) now defines build, test, coverage, browser, Compose, load and clean-install jobs. No CI result for M8 or M9 has been recorded. The [M5 crash and parity additions](evidence/m5/README.md) and the [M7 walkthroughs and anomaly matrix](evidence/m7/README.md) were recorded from local runs only. M3 passed [local SQLite feasibility checks](evidence/m3/README.md#sustained-measurements) at a recorder capacity of 2,048. See the [evidence matrix](requirements.md) for test counts and outstanding V1 requirements.

## M0 · Foundation

1. Pin .NET 10 and compatible Aspire tooling, declare Moav.slnx, central dependencies, analyzer settings and npm workspace. Verify clean restore, deterministic build, lint and formatting.
2. Create working Gateway, ServiceDefaults and AppHost. Wire liveness, readiness, structured logging, metrics, tracing and safe HTTP defaults. Start natively and through Aspire. Show telemetry and repeat without an exporter. Before a provider exists, expose only host probes and clearly indicate unavailable data services.
3. Establish fast repository verification and project dependency checks. Document exact tested prerequisites and commands. Do not create empty future projects.

**Exit** · Clean checkout can start the host, inspect probes, observe a traced HTTP request and shut down cleanly. Fast tests pass without distributed infrastructure.

**Exit notes** · On Windows, [verify.ps1](../../scripts/verify.ps1) restored the solution, built Release with zero warnings, checked formatting and dependency direction, installed the locked npm workspace, linted, built and passed both test suites. The [startup guide](../development.md#run-the-demo) covers native and Aspire startup. The AppHost run reached healthy readiness and returned system info through Vite. The native smoke captured a server trace without a collector and logged ingestion shutdown. AppHost still uses the Aspire 17 compatibility SDK and AddProject. Migration and distributed automation remain open.

## M1 · First working vertical slice

1. Define a shared JSON fixture for a.overview, two fictional A entities, two numeric measurements, one boolean and one enum. Write failing schema, stream identity, snapshot and cancellation tests first. Test doubles use manually controlled time.
2. Implement minimal immutable contracts, provider ports and A's deterministic source. Validate a catalog and prepare paths. Verify atomic rejection of an invalid report and independent current state for the two entities.
3. Add a bounded channel, ordered processor and snapshot store. Expose metadata, system information, current queries and a thin hub. Test that an observation arriving during snapshot initialization is neither silently lost nor applied twice.
4. Implement minimal public C# and TypeScript SDK methods for discovery, connection, subscription, unsubscribe and disposal. Run both against a real local gateway with the same fixtures. Verify zero leaked subscriptions.
5. Connect Vue through the npm workspace package only. Discover a numeric stream and show live values. Verify through browser automation that a changed descriptor is discoverable and disconnect is visible.
6. Add startup instructions for the working paths, trace evidence and an end-to-end smoke test. No history, operation, scenario or station controls until their actual implementations exist.

**Exit** · A generated observation reaches both SDKs and the visualization with matching source, entity, timestamp and value. This slice uses one provider. The complete three-source demonstration is required at M7–M8.

**Exit notes** · The [shared fixture](../../contracts/fixtures/a-overview/) drives catalog revision `demo-a-r1`. [LiveSubscriptionTests](../../tests/Moav.Application.Tests/LiveSubscriptionTests.cs) checks exactly-once delivery across snapshot initialization. The [browser smoke](../development.md#smoke-test-and-trace-evidence) matched one live observation across C#, Node and Vue. Two Playwright tests passed in Edge, including descriptor changes and visible disconnect. The [M8 browser suite](m8-evidence.md#workflows) has since replaced them.

State is volatile. Overflow closes the subscription with a gap and requires a new snapshot. Automatic restoration, history and operations remain open. Since M1, [generated REST types and drift checks](m2-evidence.md#sdk-fixtures-and-openapi) have landed. CI includes Node 20 and 24.

## M2 · Domain rules and quality

**Exit notes** · CAT-01 and OBS-02 passed. The [gate record](m2-evidence.md) gives the commands, suite counts and expected and observed anomalies. The [requirements matrix](requirements.md#requirements) distinguishes completed checks from later gates.

The [catalog tests](m2-evidence.md#catalog-and-composition) cover a Draft 2020-12 subset including properties, required fields, fixed array indices, local references and type and value constraints. With two slots ready per fake source, the merge emits A, B, station twice in FIFO order, or A, station twice when B is idle. M7 still needs the B and station implementations, scenarios and combined startup with the actual synthetic providers. Shared SDK fixtures establish parity for those cases only.

[Session handling](m2-evidence.md#quality-and-sessions) is volatile. The default FIFO remembers 10,000 identities and cannot detect repeats after eviction or restart. Look up the source revision via `TryGetReport(providerId, reportId, out plan)` and `plan.SourceRevision`. M3 adds optional persistence and compatible restoration.

## M3 · SQLite history and feasibility

**Exit notes** · Local Release verification passed 1,053 .NET tests and 585 Vitest tests with zero skips. The [verification matrix](requirements.md#m3-verification) covers atomic report and signal writes, stored revisions, raw queries, durable positions, receipt-time retention, pressure, coverage and restoration. [Native history](../development.md#native-history) is opt-in. The [correctness fixture](evidence/m3/README.md#correctness) checks ordered snapshots across restart and forces both bounded queues to disclose loss.

The [15-minute ADR-007 run](evidence/m3/README.md#sustained-measurements) retained all 270,000 reports at 2,048 recorder slots. All four latency targets passed and the projected database occupied 5.08 GiB per hour. [Earlier runs](evidence/m3/README.md#adapter-revisions) motivated catalog caching, smaller pages, a filtered index and a receipt-time merge. The former 1,024-slot queue lost 136 reports. The measured 2,048 slots are now the default. Raw latency covers only receipt-time signal reads without previous values. Source (the default), effective time, `IncludePrevious` and report queries were not measured. M4 still owns full history workflows, M7 the Benchmark provider and M9 endurance and deployment verification.

## M4 · History, export and delivery

**Exit notes** · Aggregation, export, pagination, filtering, mode-specific delivery, gaps and recovery are verified in both SDKs. The [exit record](m4-evidence.md) gives the commands, suite counts, a [cross-SDK parity run](m4-evidence.md#parity-runner) over one dataset and [restart and coverage checks](m4-evidence.md#restart-and-coverage). HIS-01, HIS-02, STO-02, SUB-01 and COV-01 passed. API-01 and REC-01 stay partial.

M4 leaves these open. The system capabilities, provider, health and diagnostics routes are not implemented. The two SDKs differ on the handle snapshot after a historical backfill. Request and health subscriptions belong to M5 and M7, anonymous ceilings and packaging to M6, investigation workflows to M8, and query benchmarks and endurance to M9. See [obligations by stage](m4-evidence.md#left-to-later-milestones).

## M5 · Durable requests

**Exit notes** · The request lifecycle, schema validation, progress, deduplication and deadlines are in place in the gateway and both SDKs. The [exit record](evidence/m5/README.md) gives commands, suite counts, [process-kill cases](evidence/m5/README.md#crash-boundaries), [cross-SDK parity](evidence/m5/README.md#cross-sdk-parity) and [transition coverage](evidence/m5/README.md#transition-coverage). OPS-01 and OPS-02 passed. OPS-03 stays partial.

M5 leaves these open. Provider-wide scenario changes belong to M7. Branch coverage is unmeasured. The C# watch delivers hints while the TypeScript watch delivers request details. One TypeScript pruning trigger is untested. Crash tests kill the process and do not simulate power loss. See [limits](evidence/m5/README.md#coverage-and-limits).

## M6 · Packaging, SDK parity and reference BFF

**Exit notes** · Run `node scripts/verify-m6.mjs` after [clean setup](../development.md#verify-m6-and-consume-local-packages). On Windows with SDK 10.0.405 and Node 24.21.0, the [project and workspace counts](requirements.md#m6-verification) totalled 1,969 .NET passes with four skips and 755 npm passes with one skip. Four NuGet packages and one npm tarball at 0.1.0 passed [metadata and isolation checks](m6-evidence.md#package-and-smoke-results). Installed .NET and Node 24 examples agreed, and Chromium and the two-consumer BFF smoke passed. Node 20 consumption was not run locally.

The [exit record](m6-evidence.md) covers the recovered snapshot, resource limits, one shared subscription, final release and transactional checkpoint rollback. Health, diagnostics, full telemetry, broader CI and compatibility checks continue through M9.

## M7 · Sources, scenarios and isolation

**Exit notes** · Synthetic A, B and the station run standalone and combined, with deterministic scenarios and the Benchmark provider. On Windows the .NET suites passed 2,258 tests with four skips and the npm suites 931 with one skip, three runs each. The [exit record](evidence/m7/README.md) gives commands, seeds and limits. The source-isolation walkthrough passed through both SDKs and the reference BFF, and all twelve anomaly cases passed through the gateway. PRV-01, SIM-01, SIM-02, OPS-03 and SUB-01 passed. No benchmark measurement was run.

M7 leaves these open. DEMO-01 still needs the demonstration in the Vue application, and M8 adds cross-source investigation and the seven workflows. REL-01 still needs endurance and deployment verification, and M9 adds benchmarks, Compose and clean installation checks. API-01 lacks the `/system/capabilities` route.

## M8 · Demonstration and workflows

Complete direct demonstration, cross-source investigation and seven end-to-end workflows with capability-based behavior.

**Exit notes** · The Vue application covers the seven workflows over the three sources. On Windows the .NET solution run passed 2,404 tests with four skips, Vitest 980 with one skip and Playwright 30 of 30. The [exit record](m8-evidence.md) maps each workflow to its test and pictures, and the [runbook](../../apps/demo/README.md#live-demo-runbook) gives the presenter's script. APP-01 and DEMO-01 passed locally. APP-02 stays partial.

M8 leaves these open. One BFF log test failed once in six runs and its cause is unknown. A saturated BFF consumer was not demonstrated. The headless walkthrough and the manual runbook clicks were not run. The Aspire start shows source A only. See [not run and limits](m8-evidence.md#not-run).

## Remaining milestones

| Stage | Deliverable and exit evidence |
| --- | --- |
| M9 | Compose, CI, benchmarks, endurance, failure recovery, conformance and documentation. Verify clean installations before V1 release |
| M10 | Optional isolated fictional transport milestone after V1. Core tests remain independent |

### M9 · Hardening and release

**Exit notes** · The [M9 exit record](evidence/m9/README.md) gives commands, counts and limits.

**Passed**, locally on Windows: 2,700 .NET tests with four skips and 983 npm tests with one skip, three runs each; 32 browser tests including the seven workflows; all four [branch coverage](evidence/m9/README.md#branch-coverage) targets; the static Compose checks. The load runs on a quiet machine lost no history, and five of six latency targets passed in every measured window.

**Failed**: the [eight-hour release run](evidence/m9/performance/README.md#endurance-targets) missed the 20-series one-hour query target in 84 of 96 windows. After a later fix, a two-hour run without `--release` met every latency target in all 24 windows (its first raw-page window was incomplete). The eight-hour run was not repeated.

**Not run** on the final revision: the clean-clone check, the Compose smoke and served-demo browser suite (both passed in an earlier run, before the last query and UI changes), Linux and Node 20. CI results were not checked.

**Before V1 release**: see [what remains](evidence/m9/README.md#what-remains-before-v1). In short, a passing eight-hour run, the release checks above on the release revision with a green CI run, the two missing API features, public API compatibility checks and the BFF gaps.

## Verification cadence

Keep repository commands independent of CI provider. Fast checks cover formatting, analyzers, build and unit tests. Pull requests add contracts, integration, architecture and package creation. Full verification adds distributed and browser tests, container builds and clean installation. Schedule performance and endurance separately. Link measured evidence from the [matrix](requirements.md). No automatic publication.
