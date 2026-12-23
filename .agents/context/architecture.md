# Architecture context for M0 + M1

## Target layout
Projects and packages required for M0 and M1 milestones, enforcing strict dependency direction (`docs/architecture/overview.md`).

- **src/Moav.Contracts**: Immutable public envelopes, IDs, and error models. References: None.
- **src/Moav.ServiceDefaults**: Shared Aspire/OpenTelemetry hosting configuration. References: None.
- **src/Moav.Domain**: M1 ordering, quality invariants, and snapshot models. References: `Moav.Contracts`.
- **src/Moav.Provider.Abstractions**: M1 provider ports (`IMetadataProvider`, `IReportSource`, `IProviderLifecycle`). References: `Moav.Contracts`.
- **src/Moav.Application**: M1 bounded channel, ordered processor, and in-memory snapshot store. References: `Moav.Domain`, `Moav.Contracts`, `Moav.Provider.Abstractions`.
- **src/Moav.Gateway**: REST/SignalR entry point and composition root. References: `Moav.Contracts`, `Moav.ServiceDefaults`, `Moav.Domain`, `Moav.Application`, `Moav.Provider.Abstractions`.
- **src/Moav.AppHost**: .NET Aspire orchestration. References: `Moav.Gateway`.
- **providers/Moav.Provider.SyntheticUavA**: M1 deterministic source A implementation. References: `Moav.Provider.Abstractions`, `Moav.Contracts`.
- **src/Moav.Client**: C# NuGet SDK. References: `Moav.Contracts`.
- **packages/client**: TypeScript npm package (`@moav/client`). References: None.
- **apps/demo**: Vue 3 reference application. References: `@moav/client` (via workspace).
- **contracts/fixtures/ (or synthetic/)**: Shared JSON fixtures for `a.overview`.

## ADR map
Constraints for M0/M1 derived from `docs/decisions/README.md`.

- **ADR-001**: Constrains M1. Single gateway process per deployment (`docs/architecture/overview.md`).
- **ADR-002**: Constrains M1. Signal has one owning report and explicit `valuePath` (`docs/specification/contracts.md`).
- **ADR-003**: Constrains M1. Use JSON Schema Draft 2020-12 for report validation (`docs/specification/contracts.md`).
- **ADR-004**: Constrains M1. Uses exactly one provider (`demo.uav-a`) for the first slice.
- **ADR-005**: Constrains M1. Bounded channels for backpressure/loss disclosure (`docs/specification/contracts.md`).
- **ADR-006**: Constrains M1. Live publication may precede persistence (M1 is in-memory only).
- **ADR-007**: Deferred to M3. M1 uses in-memory snapshot store.
- **ADR-008**: Constrains M1. REST for queries/actions; SignalR for live events (`docs/specification/api.md`).
- **ADR-009**: Deferred to M5. M1 excludes durable asynchronous requests.
- **ADR-010**: Constrains M1. SDK behavioral parity between C# and TS (`docs/specification/sdk.md`).
- **ADR-011**: Deferred to M6. M1 uses direct SDK-to-Gateway connection.
- **ADR-012**: Constrains M0. Aspire/OpenTelemetry for service orchestration (`docs/specification/operations.md`).
- **ADR-013**: Constrains M0/M1. Synthetic-only data, no authentication (`docs/specification/README.md`).
- **ADR-014**: Deferred to M4. M1 focuses on simple delivery without complex recovery.
- **ADR-015**: Constrains M1. Generic JSON data only; no provider-supplied UI (`docs/specification/operations.md`).

## Contracts in scope
Exact M1 types and methods required for the first vertical slice (`docs/specification/contracts.md`, `docs/specification/api.md`).

- **IncomingReport**: `providerId`, `entityId?`, `schemaVersion`, `sourceSessionId?`, `observationId`, `sourceTimestamp`, `receivedTimestamp`, `data` (JSON object).
- **Descriptors**: `providerId`, `id`, `reportId`, `valuePath` (JSON Pointer), `valueType`, `unit`, `categoryPath[]`.
- **Signal Observation**: `parentRef`, `signalId`, `value`, `sourceTimestamp`, `receivedTimestamp`, `flags`.
- **Stream Key**: `(providerId, entityId?, signalId|reportId)`.
- **Quality/Freshness**: `validity` (valid, invalid), `availability` (present, null, absent), `freshness` (fresh, stale).
- **REST Routes**: `GET /system/info`, `GET /catalog`, `POST /current/signals/query`.
- **SignalR Methods**: `SubscribeSignals`, `Unsubscribe`.
- **SignalR Events**: `Snapshot`, `SnapshotComplete`, `SignalBatch`.

## Toolchain and commands
Standard repo environment and verification for M0/M1 (`docs/architecture/overview.md`, `docs/implementation/roadmap.md`).

- **Runtime**: .NET 10 SDK (pinned in `global.json`), Node LTS (Node 20 compatibility floor).
- **Orchestration**: .NET Aspire AppHost.
- **Workspaces**: npm workspaces with a single `package-lock.json`.
- **Formatting/Lint**: `.editorconfig`, `Directory.Build.props` (Analyzers, WarningsAsErrors), ESLint, Prettier.
- **Verification**: `dotnet build`, `dotnet test`, `npm test`, `scripts/verify.*` (fast verification script).

## Test obligations
M0/M1 verification requirements (`docs/implementation/roadmap.md`, `docs/specification/verification.md`).

- **TDD-First**: Failing schema, stream-identity, and cancellation tests must precede implementation.
- **Controlled Time**: All time-dependent logic (stale-after, source vs receipt) must use `TimeProvider` fakes.
- **Snapshot Race**: Explicit test for observations arriving during snapshot initialization.
- **SDK Parity**: Verify C# and TS SDKs against the same gateway fixture and check for zero leaked subscriptions.
- **Playwright**: Browser automation must verify descriptor discovery and live value updates in the Vue app.
- **E2E Smoke**: Full path (Source A -> Gateway -> SDK -> Vue) with matching values and timestamps.

## Conflicts, ambiguities and risks
- **Persistence Gap**: `docs/specification/contracts.md` requires "restored provenance," but SQLite is M3. **Resolution**: M1 uses a mock/null persistence layer; state is volatile.
- **API Availability**: `api.md` lists `/system/info`, but M0 roadmap says "expose only host probes" before a provider exists. **Resolution**: M0 implements `/health/live` and `/health/ready`; M1 adds catalog/info once Provider A is wired.
- **Schema Dialect**: `contracts.md` proposes JSON Schema Draft 2020-12. **Risk**: Cross-language validator parity (C# vs TS). **Resolution**: M1 uses a strictly tested subset of Draft 2020-12 as specified in `VAL-01`.
- **Versioning**: Roadmap mentions "catalog revisions" and "API versions." **Ambiguity**: Is the catalog revision a hash or a GUID? **Resolution**: M1 uses the fixture ID `demo-r1` as the revision string.

## Orchestrator decisions (Claude, binding for all tasks)

- **Corrections to the map above.** `IncomingReport` carries no gateway fields: the gateway stamps `receivedTimestamp`, `observationRef`, `ingestionSequence` and `gatewaySessionId` on admission and never trusts provider values (contracts.md "Processing order" 1). Provider supplies `providerId`, optional `entityId`, `reportId`, `schemaVersion`, optional `sourceSessionId`, optional `observationId`, optional `sourceTimestamp`, `data`. Signal observations carry `observationRef` (parent), `signalId`, stream key, logical `value`, `availability`, `validity`, `flags`, `sourceTimestamp?`, `receivedTimestamp`, `effectiveTimestamp`, `ingestionSequence` (decimal string). `/system/info` is added in M1 (T-07), not M0.
- **Shared-file ownership (agent workflow only).** `Moav.slnx` and `Directory.Packages.props` are created by T-01 and afterwards edited ONLY by the orchestrator at merge time. A task adding a project builds/tests it by path; the orchestrator adds it to `Moav.slnx` in the merge commit. If a task needs a NuGet package not in `Directory.Packages.props`, it uses `VersionOverride` on its `PackageReference`; the orchestrator centralizes it on merge. `package.json` (root) workspaces are `packages/*` and `apps/*`, so npm tasks never edit the root file. This is a rule for concurrent agent tasks, not a repository convention: `docs/development.md` documents the permanent human workflow (add projects to `Moav.slnx`, versions to `Directory.Packages.props`) and must NOT mention agent ownership.
- **Toolchain.** .NET SDK 10.0.405 is installed and pinned (`rollForward: latestFeature`). TFM `net10.0`. Node 24 LTS for development. The Node 20 compatibility floor applies to published/consumed packages (`@moav/client` declares `engines.node >= 20` and must avoid APIs newer than Node 20.0); the private root dev workspace may require newer Node for its tooling (`>= 20.19`, required by ESLint 9 dependencies). Testing on Node 20 is a separate matrix job scheduled for M9 (roadmap verification cadence) and is recorded as a known limit until then. Test framework: xUnit v3 + `Microsoft.Extensions.TimeProvider.Testing` (FakeTimeProvider). Packages shipped with the .NET 10 runtime/ASP.NET Core (Microsoft.AspNetCore.*, Microsoft.Extensions.* from dotnet/runtime) stay on 10.0.x. Packages from dotnet/extensions (Http.Resilience, ServiceDiscovery, TimeProvider.Testing, Diagnostics.Testing) use their own 10.N line, which targets net10.0. JSON Schema validation uses Corvus.Json.Validator (Apache-2.0, Draft 2020-12); JsonSchema.Net is excluded because of its OSMF EULA licence.
- **Verification commands** (all tasks must leave these green): `dotnet build Moav.slnx -c Release`, `dotnet test Moav.slnx -c Release`, `dotnet format Moav.slnx --verify-no-changes`, `npm run lint`, `npm run format:check`, `npm test` — wrapped by `scripts/verify.sh` / `scripts/verify.ps1`.
- **Fixture revision.** The a.overview fixture catalog revision is `demo-a-r1` (single-provider M1 fixture). `demo-r1` in the contracts.md example belongs to the future combined catalog; do not align them.
- **Fixture names.** Only provider, fixture and test code may mention `demo.uav-a`, `unit-a`, `a.overview`. Gateway core, SDKs and the Vue app must discover them.
- **Hosting decisions from T-02.** `/health/ready` returns 503 (provider entry Unhealthy, "no provider configured") until a provider is composed; T-07 turns it healthy once the catalog validates and the provider starts. Default dev URL is `http://127.0.0.1:5080` (launch profile only; Aspire/Compose set `ASPNETCORE_URLS`). `AllowedHosts` is limited to loopback names; Compose must override it. Known limit: Aspire 17 marks `Aspire.AppHost.Sdk` and `AddProject<T>` obsolete; the AppHost suppresses ASPIRE012/CS0618 locally. Migrating to `Aspire.Hosting.Dotnet`/`AddDotnetProject` is a follow-up, not M0/M1 scope.
- **Test runner.** `dotnet test` runs in Microsoft.Testing.Platform mode (`global.json`). Use `dotnet test --project <csproj>` for one project and `dotnet test --solution Moav.slnx` for all. Test projects (name ends in `.Tests`) get xunit.v3 automatically; use `TestContext.Current.CancellationToken` and `FakeTimeProvider`.
- **JSON Schema runtime compilation.** Corvus.Json.Validator compiles validators with Roslyn at runtime. Every entry project that loads catalogs through `Moav.Application` (Gateway, its test projects, any host) MUST set `<PreserveCompilationContext>true</PreserveCompilationContext>`; otherwise schema preparation fails with "type or namespace 'System' could not be found". Schema preparation is serialized and happens once per schema at catalog load (~0.5 s each).

### Decisions after the T-05/T-06/T-07 Codex reviews (2026-12-20, binding)
- **StreamKey wire name.** The third component of a signal stream key is `signalId` on the wire (api.md), C# property `Id`. Fixture `expected/extractions.json` uses `signalId`.
- **Subscription acknowledgement ordering.** After an accepted `SubscribeSignals`, the gateway first sends the `SubscriptionAck` event (HubNames.SubscriptionAck, same payload as the invocation result) to the caller, then `Snapshot`* and `SnapshotComplete` (when requested), then live `SignalBatch`es. The event stream therefore follows api.md exactly; the invocation result repeats the ack. SDKs drive state from the events and treat the invocation result as confirmation/rejection.
- **Loss is never silent.** When a subscription's bounded queue loses observations (overflow, including during snapshot initialization), the gateway sends `DeliveryGap` (lost count, last delivered batchSequence, reason `queueOverflow`, closed=true) and closes the subscription; the client must resubscribe with a snapshot. Full in-place reinitialization is a later milestone.
- **No provider configured = host probes only** (as in M0): REST /api/v1 and the hub are not mapped; /health/live 200, /health/ready 503.
- **Receipt time is stamped at admission** (when the pump takes a report from the provider), carried with the report through the bounded channel; the single processor assigns ingestion sequence and observationRef in channel order (= admission order with one pump per provider).
- **Report value validation.** A report whose declared signal values contradict the descriptor's logical type (integer ranges, finite numbers, enum membership, boolean/string kinds) or whose declared per-signal timestamp is present but not a valid UTC timestamp is rejected atomically, before the duplicate window is touched.
- **Freshness** uses the receipt time of the last eligible measurement (availability present or null); absences do not refresh it.
- **Delivery modes.** `Latest` routes only observations that changed current state; `OnChange` delivers when value, availability, validity or quality flags (excluding duplicate) change per stream; `EveryObservation` delivers every eligible occurrence.
- **Report state** (latest eligible occurrence per origin/entity/report) is maintained alongside signal state; REST exposure is a later milestone.
- **--validate-config** is part of T-07: validates options and prepares the configured catalog, exits 0/1, never starts ingestion.
- **Batching:** split by 500 items and 256 KiB serialized size; the 50 ms delay counts from the oldest pending eligible observation.
- **Synthetic provider sessions** are unique per start (start time + random suffix) and excluded from determinism comparisons.

### Decision after the T-09 round-3 review: OpenAPI-generated TS REST types are deferred
- `sdk.md` asks for TypeScript REST types generated from OpenAPI, but M1 has no OpenAPI document: the gateway does not publish one, and no M0/M1 task owns one. For M1, `@moav/client` keeps hand-written REST wire types, backed by the runtime validation in `validate.ts`.
- Follow-up after M1: the gateway publishes an OpenAPI document (Microsoft.AspNetCore.OpenApi, with a checked-in `contracts/openapi/v1.json` and a drift test), and the TS SDK generates its REST wire types from it, with a drift-check script. Reviewers must not block M1 tasks on this.

## Update (2026-12-23): OpenAPI deferral reversed

T-22 implemented the deferred follow-up. The gateway now publishes `/openapi/v1.json`, generated at build time with Microsoft.AspNetCore.OpenApi. `packages/client/src/generated/rest.ts` is generated from it with openapi-typescript and replaces the hand-written REST types; runtime validation stays. `npm test` (`node scripts/openapi.mjs --check`) fails when the gateway document and the checked-in types diverge.
