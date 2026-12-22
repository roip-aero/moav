# Implementation roadmap

**Status** · M0 and the single-provider M1 slice are implemented locally. See the [evidence matrix](requirements.md#m0-and-m1-verification) for test counts and outstanding V1 requirements.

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

**Exit notes** · The [shared fixture](../../contracts/fixtures/a-overview/) drives catalog revision `demo-a-r1`. [LiveSubscriptionTests](../../tests/Moav.Application.Tests/LiveSubscriptionTests.cs) checks exactly-once delivery across snapshot initialization. The [browser smoke](../development.md#smoke-test-and-trace-evidence) matched one live observation across C#, Node and Vue. Two [Playwright tests](../../apps/demo/e2e/live-signal.spec.ts) passed in Edge, including descriptor changes and visible disconnect.

State is volatile. Overflow closes the subscription with a gap and requires a new snapshot. Automatic restoration, history and operations remain open. TypeScript uses hand-written REST types and runtime validation until the gateway publishes OpenAPI and generation and drift checks are available. Node 20 compatibility still needs the M9 matrix.

## Remaining milestones

| Stage | Deliverable and exit evidence |
| --- | --- |
| M2 | Complete domain rules, provider conformance, controlled time and quality fixtures. Exercise three fake sources for collision, fairness and identity tests before storage design freezes |
| M3 | SQLite, raw queries, retention, coverage, restoration and durable positions. Use a small load fixture before full Benchmark provider exists. Measure storage and query feasibility before expanding history. Revise adapter if required |
| M4 | Aggregation, export, pagination, filtering, mode-specific delivery, gaps and recovery verified in both SDKs |
| M5 | Durable request lifecycle, schema validation, progress, deduplication, deadline and crash tests |
| M6 | Installable packages, isolated examples, reference BFF and shared subscription verification |
| M7 | Real synthetic A, B and station standalone and combined. Finish deterministic scenarios, Benchmark provider and source-isolation walkthrough |
| M8 | Complete direct demonstration, cross-source investigation and seven end-to-end workflows with capability-based behavior |
| M9 | Compose, CI, benchmarks, endurance, failure recovery, conformance and documentation. Verify clean installations before V1 release |
| M10 | Optional isolated fictional transport milestone after V1. Core tests remain independent |

## Verification cadence

Keep repository commands independent of CI provider. Fast checks cover formatting, analyzers, build and unit tests. Pull requests add contracts, integration, architecture and package creation. Full verification adds distributed and browser tests, container builds and clean installation. Schedule performance and endurance separately. Link measured evidence from the [matrix](requirements.md). No automatic publication.
