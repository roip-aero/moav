# Architecture and dependency model

The gateway is a single-process modular monolith with bounded in-process channels. It owns application-facing state. Deploy one process per set of local database files. Independent deployments have separate files, session identities and configuration.

```mermaid
flowchart TB
  Demo[Vue reference consumer] --> TS[TypeScript SDK]
  App[Engineering frontend] --> BFF[Application BFF]
  BFF --> Local[(Application records)]
  BFF --> CS[C# SDK]
  Tool[Standalone tool] --> CS
  CS --> Edge
  TS --> Edge
  subgraph Gateway
    Edge[REST and SignalR] --> Services[Catalog, state, subscriptions and requests]
    Services --> History[(history.db)]
    Services --> Ledger[(requests.db)]
    Ingest[Validate, extract, order] --> Services
    Ingest --> History
  end
  A[Synthetic UAV A] --> DemoAdapter
  B[Synthetic UAV B] --> DemoAdapter
  S[Synthetic ground station] --> DemoAdapter
  DemoAdapter[Combined demo provider] --> Ingest
  Services -->|Registered local operations| DemoAdapter
```

Aspire AppHost orchestrates local processes. ServiceDefaults configures hosted services. SDK packages use ordinary HTTP and SignalR transports. An independent application may host its own BFF and database, transform observations, manage downstream users and expose domain contracts. It never opens the gateway databases. A direct consumer uses the SDK throughout, including utilities and state stores.

## Proposed repository

| Path | Responsibility and permitted references |
| --- | --- |
| src/Moav.Contracts | Immutable public envelopes, IDs and errors. No hosting, provider or persistence references |
| src/Moav.Domain | Ordering, quality and lifecycle invariants. May reuse stable contract types |
| src/Moav.Provider.Abstractions | Provider ports and incoming models. References Contracts |
| src/Moav.Application | Use cases, workers, persistence ports. References Domain, Contracts and provider abstractions |
| src/Moav.Infrastructure.Sqlite | Implements application storage ports using Microsoft.Data.Sqlite |
| src/Moav.Gateway | REST, thin hub and composition root. Selects concrete adapters through DI |
| src/Moav.Client | NuGet SDK. References Contracts, never gateway implementations |
| src/Moav.AppHost and src/Moav.ServiceDefaults | Orchestration and shared hosting configuration. No domain definitions |
| providers/Moav.Simulation | Deterministic generator library independent of the gateway |
| providers/Moav.Provider.{SyntheticUavA,SyntheticUavB,GroundStation,Demo,Benchmark} | Concrete adapters. Only Demo composes three sources |
| packages/client and apps/demo | Independent npm package and Vue reference application |
| examples/Moav.Examples.Bff, examples/dotnet, examples/typescript | Consumer examples using public package surfaces |
| tests, benchmarks, contracts, synthetic | Conformance library, suites, load harness, transport snapshots and fixtures |
| deploy, scripts, docs | Deployment assets, reproducible local verification and documentation |

Organize code by feature within each project. Use built-in DI, explicit services, purpose-specific ports and ordinary method calls. Keep behavioral domain models separate from serialized DTOs where semantics differ. Avoid generic repositories, mandatory mediator or mapping frameworks, distributed messaging and event sourcing. Introduce projects as working boundaries emerge.

## Provider ports

| Port | Contract |
| --- | --- |
| IMetadataProvider | Load a consistent revision of descriptors, supported entities and optional capabilities |
| IReportSource | ReadAsync(CancellationToken) returns IAsyncEnumerable of immutable IncomingReport |
| IProviderLifecycle | Initialize, start, stop and release resources with cancellation |
| IProviderHealth | Expose connectivity, activity, reason codes and transitions |
| IOperationProvider | Optional ExecuteAsync(context, progress, cancellationToken) returns eventual OperationOutcome |

Core ports are mandatory. Entities, observation identity, source time, operations, cancellation, progress, diagnostics and simulation controls are capability-driven. A read-only implementation supplies no dummy handlers. Transport parsing and provider buffers stay behind the port. The gateway owns validation, extraction, history, request identity and client recovery. The conformance package exercises the public ports with controlled synthetic fixtures.

## Build and release

Use Moav.slnx, pinned .NET 10 SDK in global.json, central NuGet versions, deterministic builds, nullable types, analyzers, warnings as errors and .editorconfig. Use npm workspaces with one lockfile, strict TypeScript, ESLint, Prettier and isolated package installation checks. Use a supported Node LTS for development and test the accepted Node 20 compatibility floor separately. Build locally before distribution. Coordinate 0.x prereleases and 1.0.0 versions across packages. Keep API, catalog, payload, storage, fixture and export versions independent. No registry publication is implied.
