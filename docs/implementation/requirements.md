# V1 requirements and evidence matrix

Each row groups related decisions into a testable requirement. Question ranges trace the original decisions, including later amendments. All implementation and test evidence is pending. Update the status cell with links to test results as milestones pass. See [verification](../specification/verification.md) for workloads and [roadmap](roadmap.md) for gates.

| ID | Interview | Required behavior and acceptance evidence | Gate | Status |
| --- | --- | --- | --- | --- |
| SYS-01 | Q1–10 | Shared or dedicated stateful deployment, synthetic-only, no auth. Two clients see the same state | M1–M9 | Planned |
| CAT-01 | Q11–15 | Stable namespaced identities, independent entities, explicit fields and fixed array indices verified by fixtures | M2 | Planned |
| VAL-01 | Q16–19 | Both SDKs preserve logical values, schema constraints and exact numeric strings | M2–M6 | Planned |
| OBS-01 | Q20–26 | Source and receipt time, atomic rejection, catalog snapshots and history revisions verified across restart | M3 | Planned |
| OBS-02 | Q27–34 | Absence, null, repeated, late, stale and duplicate fixtures preserve distinct outcomes and semantic identity | M2 | Planned |
| PRV-01 | Q35–40 | Read-only and operation-capable adapters pass applicable conformance tests after restart selection | M7 | Planned |
| ING-01 | Q41–45 | Saturated bounded queues, ordered updates and snapshot lookups verified under load | M3 | Planned |
| REL-01 | Q46–52 | Fault storage, restore compatible state, reconnect, drain and replace provider with unchanged consumers | M7–M9 | Planned |
| STO-01 | Q53–57 | Parent and children commit atomically through replaceable storage ports. Measure individual row feasibility | M3 | Planned |
| STO-02 | Q58–61 | Receipt-time retention, disk pressure, repeated samples and preservation through export verified | M4 | Planned |
| HIS-01 | Q62–67 | Multi-stream filters, clocks, cursors and preceding values pass concurrent writes and retention cases | M4 | Planned |
| HIS-02 | Q68–74 | Preserve peaks, transitions, empty buckets and parent links. Validate CSV and self-contained bundle | M4–M9 | Planned |
| API-01 | Q75–81 | REST works offline from hub, ETags, structured errors, versioned OpenAPI and single JSON hub verified | M4 | Planned |
| SUB-01 | Q82–89 | Atomic updates, snapshot boundary, mode-specific queues, discontinuities and slow clients tested | M4 | Planned |
| REC-01 | Q90–96 | Restore valid handles independently, reconcile version and coverage, enforce anonymous ceilings | M4–M6 | Planned |
| OPS-01 | Q97–105 | Registered schema-only operations, target validation and durable idempotent submission under races | M5 | Planned |
| OPS-02 | Q106–114 | Exercise every terminal path, cancellation races, invalid output and crash recovery | M5 | Planned |
| OPS-03 | Q115–120 | Filter shared lifecycle events, reconcile REST results and test provider-wide scenario changes | M5–M7 | Planned |
| SDK-01 | Q121–130 | Language-native parity, explicit connection, .NET DI and browser and Node consumption | M6 | Planned |
| SDK-02 | Q131–139 | Validate typed reads, bounded caches, retries, independent cancellation and disposal | M6 | Planned |
| PKG-01 | Q140–142 | Isolated packages and shared fixtures run through both example suites | M6 | Planned |
| APP-01 | Q143–152 | Direct consumer discovers capabilities, compares entities and drills into parent reports | M8 | Planned |
| APP-02 | Q153–159 | Generic JSON operations, bounded buffers and seven workflows pass without JSONForms | M8 | Planned |
| BFF-01 | Q160–169 | One long-lived upstream client, two downstream consumers, isolated contracts, storage and recovery | M6–M9 | Planned |
| SIM-01 | Q170–178 | Recoverable delivery, seeded generators and controlled reset yield repeatable logical sequences | M7 | Planned |
| SIM-02 | Q179–187 | Compare attempted and emitted counts to observed anomalies. Prove independent implementations | M7 | Planned |
| EXT-01 | Q186 | Isolated transport disabled by default, no dependency in core test run | M10 | Optional |
| DEP-01 | Q188–194 | Native, Aspire and Compose validate equivalent typed settings and reject bad catalogs | M9 | Planned |
| TEL-01 | Q195–203 | Traces cross BFF and gateway. Counters distinguish pause, silence and failure without payload logging | M6–M9 | Planned |
| ENV-01 | Q204–210 | Loopback exposure, limits, degraded startup, independent health, volumes and safe migration tested | M9 | Planned |
| TST-01 | Q211–219 | .NET 10, conformance, fixture parity and Aspire distributed tests run in clean environment | M9 | Planned |
| TST-02 | Q220–226 | Crash, races, two workload profiles, mixed run and endurance targets backed by measurements | M9 | Planned |
| CI-01 | Q227–230 | Enforce boundaries and coverage and verify clean package consumption | M9 | Planned |
| REP-01 | Q231–241 | Moav project names, dependency graph, workspace and coordinated package metadata checked | M0–M6 | Planned |
| DOC-01 | Q242–250 | Maintain glossary, decision records, staged acceptance criteria and evidence at every exit | M0–M9 | Planned |
| COV-01 | Q251–253 | Reconcile coverage, compatible revision history and persisted checkpoints after restart and reset | M4 | Planned |
| ARC-01 | Q254–258 | Optional capabilities, isolation, independent hosting and generic JSON input verified before release | M9 | Planned |
| DEMO-01 | Q259–260 and final scope | Two independent synthetic UAV providers and exactly one station operate together. Interrupt B without stopping A or station. Repeat standalone | M7–M8 | Planned |
