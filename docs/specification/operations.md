# Hosting and operational behavior

## Development modes

Use .NET 10 LTS, ASP.NET Core and SignalR. Aspire AppHost orchestrates the gateway, Vue app and optional reference BFF. Share AddServiceDefaults configuration for standard logging, OpenTelemetry, OTLP when configured, probes, discovery and HTTP resilience with SDK retries excluded. Keep business models outside ServiceDefaults. Expose local diagnostics through the Aspire Dashboard with its own built-in safeguards. Public SDK libraries use standard instrumentation abstractions only.

Native IDE/CLI, hybrid local clients with containerized gateway and Compose are equivalent supported paths. Default Compose starts gateway and demo with separate persistent storage for history and requests including WAL. Profiles add bff, benchmark and eventually transport. Omit empty profiles. No mandatory external collector, broker, database server or monitoring stack. Publish host ports on loopback, use internal service networking and explicit origin allowlists for browsers including WebSockets. Origin filtering does not authenticate users. Allow explicit isolated development network configuration only.

## Configuration and startup

Use typed .NET options in Gateway, Provider, Ingestion, Subscriptions, History, Requests, Simulation, Diagnostics and Logging. Load appsettings.json, environment-specific settings, environment variables with double underscores and command-line overrides in ascending precedence. Proposed combined selection uses Provider__Type=Demo and Provider__InstanceId=demo.combined. Include a --validate-config mode without ingestion. Fail with the option path on invalid supplied values. Defaults apply only to omitted optional values. Restart to change catalogs, providers, resource ceilings or storage. Logging changes and approved simulation operations may be dynamic.

1. Validate configuration and compose one provider. Load catalogs and prepare schemas and extraction plans. Fatal configuration errors prevent readiness.
2. Open separate databases and check ordered transactional forward migrations. Refuse incompatible access. Preserve data on failure. Destructive conversions and explicit development resets require deliberate action. Never auto-delete.
3. Recover ledger and compatible state. Start bounded workers and subscriptions, then provider lifecycle. Complete core readiness without waiting indefinitely for a disconnected provider.
4. Expose liveness for the essential process, readiness for initialized core APIs and operational health per component and source. Provider connectivity passes through initializing, connecting, connected, degraded, reconnecting, faulted, stopping and stopped as applicable. Track activity separately as active, paused, silent, degraded or unavailable. Retry recoverable failures with capped backoff and jitter. Publish transitions with reason and time. BFF reports its own health and upstream state independently.
5. On shutdown mark stopping, reject new operations, stop generation and dispatch, complete and drain admitted observations, flush persistence, account for unresolved requests, notify clients and release resources. Default deadline 15 seconds. Record remaining counts on expiry.

## Resource ceilings

| Scope | Provisional default |
| --- | --- |
| Gateway | 30 connections, 16 historical queries, two exports, 100 entities and 100,000 active stream identities |
| Connection | 500 selected signal streams interactively or at least 2,000 under the BFF configuration, 50 report streams |
| SDK | Four concurrent historical queries cooperatively per instance |
| Inputs | 256 KiB per incoming report or operation input, 1 MiB operation output, depth 32, identifiers 256 characters |
| Execution | [Request limits](requests.md), [delivery limits](api.md) and [retention](history.md) |

All queues require explicit capacities, overflow policy, depth instrumentation and cancellation. Validate against measured workloads. Anonymous identities cannot enforce per-user quotas. Return actionable limit errors.

## Evidence and degradation

Instrument with ILogger structured templates, ActivitySource, W3C context and Meter. Propagate trace and correlation across BFF, SDK, gateway and queued operations. Export traces, metrics and structured logs to configured OTLP collectors without blocking service. Use developer console or JSON container logging. No routine observation payloads, per-sample traces, arbitrary inputs or stack traces in diagnostics. Rate-limit repeated failures. Avoid high-cardinality identifiers as metric labels.

Measure report intake, accepted/rejected observations, extraction, duplicates, late arrivals, known loss, queue depth and wait, persistence lag and batch duration, database size, retention and query times, client and subscription counts, batch latency, gaps, slow consumers, request counts, duration, timeouts and indeterminate outcomes. Distinguish source gaps from gateway loss.

A disconnected source leaves history and cached state usable. Storage failures degrade only dependent features. Ledger failure closes new admission. REST continues when real-time transport fails. Telemetry failure cannot stop ingestion. Independently test these cases and reconcile state after recovery.
