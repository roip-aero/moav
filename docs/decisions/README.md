# Architecture decision records

Accepted V1 design decisions. The composition strategy in ADR-004 implements the final demonstration requirement and should be checked during the first integration test. These records describe design consequences, not completed code.

| ID | Decision and reason | Consequence |
| --- | --- | --- |
| ADR-001 | Modular monolith with ports and adapters keeps deployment local | Single gateway writer and process per deployment |
| ADR-002 | Reports preserve observation context. Stable signals support independent consumers | Each signal has one owning report and an explicit path |
| ADR-003 | JSON Schema supports unknown payloads without consumer rebuilds | Validate dynamic boundaries and preserve old schemas |
| ADR-004 | Fixed synthetic composition brings two UAVs and a station into one catalog | Keep one configured adapter and SDK connection. Preserve origin, fairness, independent failures and standalone startup. General multi-provider routing stays deferred |
| ADR-005 | Bounded channels contain resource use | Backpressure controllable inputs and disclose uncontrollable loss |
| ADR-006 | Independent live publication limits database-induced delay | Recent data may be uncommitted or lost |
| ADR-007 | SQLite minimizes deployment requirements | Individual rows and indexes require an early measured feasibility gate |
| ADR-008 | REST handles queries and actions, SignalR handles live events | Reconcile notifications from authoritative state |
| ADR-009 | Durable asynchronous acceptance resolves ambiguous submission retries | Persist before 202 and avoid automatic reexecution |
| ADR-010 | Framework-independent SDKs allow diverse consumers | Share wire fixtures and enforce behavioral parity |
| ADR-011 | Support direct applications and application-owned BFFs | Domain logic, downstream sessions and long-term records belong to consumers |
| ADR-012 | Aspire and OpenTelemetry standardize service development | Native and Compose paths remain independent of AppHost |
| ADR-013 | Synthetic-only, trusted development deployments | No production inputs or network bridge. Shared clients have equal access |
| ADR-014 | Recoverable delivery with explicit gaps keeps resources bounded | Durable positions, coverage and idempotent backfill, without lossless guarantees |
| ADR-015 | Separate data validation from presentation | Generic JSON operation inputs and outputs. No provider UI or JSONForms |
