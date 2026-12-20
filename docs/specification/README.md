# Moav V1 · Consolidated specification

**Planning baseline** · Consolidates interview decisions Q1–Q260 with the final three-source demo requirement. Requirements describe the intended release. No implementation, compatibility, throughput or durability claim has been verified. The [requirements matrix](../implementation/requirements.md) tracks evidence.

## What V1 must demonstrate

Start a shared gateway externally with completely invented observations. Discover both UAV providers and the ground station in one catalog. Monitor all three concurrently through one SDK client. Interrupt one source, inspect the affected history, restore subscriptions and establish which observations were recoverable. Repeat through a BFF without giving its frontend gateway dependencies.

The same binaries must run against each synthetic provider independently. Switching configured providers requires a restart. An application can use a dedicated gateway for isolation. The primary development path needs neither an external network nor a separate simulator.

| Read in order | Defines |
| --- | --- |
| [Vocabulary](../../GLOSSARY.md) | Public terms and identities |
| [Architecture](../architecture/overview.md) | System boundaries, project dependencies and BFF ownership |
| [Synthetic demonstration](simulation.md) | Three sources, composition, deterministic scenarios and failure isolation |
| [Contracts and ingestion](contracts.md) | Types, identity, validation, ordering and quality |
| [Historical investigation](history.md) | Storage, retention, query semantics, coverage and recovery |
| [REST and SignalR](api.md) | Versioned routes, errors, subscriptions and replay boundaries |
| [Application requests](requests.md) | Acceptance, execution, cancellation and restart behavior |
| [SDKs and consumers](sdk.md) | Package contracts, lifetimes and reference applications |
| [Operations and deployment](operations.md) | Aspire, OpenTelemetry, limits and failure behavior |
| [Verification](verification.md) | Conformance, workloads and evidence |
| [Decision records](../decisions/README.md) | Alternatives, rationale and consequences |
| [Delivery plan](../implementation/roadmap.md) | Detailed first milestones and release gates |

## Scope and trust

All providers, fixtures, samples, benchmarks and optional transport data must be independently invented. Use no restricted ICDs, platform characteristics, real logs, production addresses, internal configuration or network bridges. Do not model vehicle control, issue commands to equipment, forward packets, run arbitrary scripts or expose an arbitrary destination. The ground station is a fictional observation source. The demonstration software has no vehicle control function.

V1 has no login, identity service, roles, tokens or authorization. All clients sharing a gateway can inspect history, submit registered mock operations, change shared simulation state and request cancellation of others’ work. Application IDs convey no authority. Use dedicated deployments when isolation is required. Keep development exposure local by default.

## Scope limits

V1 excludes clustered gateways, dynamic provider loading or switching, general provider federation, live catalog replacement, delta reports, a calculation engine, unit conversion, automatic interpolation, guaranteed lossless archival, persistent investigation projects, interactive replay and dashboard design. Application business workflows and long-term records belong to consumers. JSONForms, layout metadata and provider-supplied presentation behavior are excluded. Optional synthetic transport follows V1 separately.

## Decisions that reconcile earlier requirements

- A combined demo adapter satisfies simultaneous operation while preserving one active provider registration. See [ADR-004](../decisions/README.md).
- Each application owns its gateway boundary. A BFF frontend can remain entirely unaware of Moav.
- The 500-stream interactive ceiling is configurable. The BFF profile raises it to at least 2,000 per connection. Per-SDK query concurrency is cooperative.
- Live observations may precede persistence. Accepted operations must already be durable. Historical coverage describes the recorder only.
- The implementation uses .NET 10 LTS throughout. Aspire and OpenTelemetry are standard for hosted C# services. Public packages have no Aspire dependency.
