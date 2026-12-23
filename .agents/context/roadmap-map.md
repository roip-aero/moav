# Moav V1 Implementation Roadmap Mapping (Milestones M2..M9)

This document maps remaining milestones M2 through M9, detailing required evidence, specification sections, component boundaries, dependencies, open questions, and the Vue demo UI requirements for M8.

---

## Milestone M2 · Domain Rules, Quality Fixtures & Conformance

### 1. Requirements & Roadmap Exit Evidence
- **Requirements Satisfied:** CAT-01 (Q11–15), OBS-02 (Q27–34).
- **Roadmap Exit Evidence:** Complete domain rules, provider conformance, controlled time and quality fixtures. Exercise three fake sources for collision, fairness and identity tests before storage design freezes.

### 2. Specification Sections
- `docs/specification/contracts.md#catalog`
- `docs/specification/contracts.md#value-semantics`
- `docs/specification/contracts.md#quality-and-restoration`
- `docs/specification/simulation.md#synthetic-demonstration`
- `docs/specification/simulation.md#composition-rules`
- `docs/specification/simulation.md#anomaly-tests`

### 3. Components Touched
- `Moav.Domain`
- `Moav.Application`
- `Moav.Provider.Abstractions`
- `Moav.Provider.SyntheticUavA` (and stubs/mocks for B and Ground Station)
- Conformance test suites (`tests/Moav.Domain.Tests`, new provider conformance test harness)

### 4. Dependencies & Open Questions
- **Dependencies:** Relies on M0/M1 base contracts, immutable envelopes, and single-provider streaming infrastructure.
- **Open Questions & Ambiguities:** Exact subset of JSON Schema Draft 2020-12 validation rules supported uniformly across language boundaries without heavy external runtime overhead.

---

## Milestone M3 · SQLite Persistence, Queries & Retention

### 1. Requirements & Roadmap Exit Evidence
- **Requirements Satisfied:** STO-01 (Q53–57), ING-01 (Q41–45 partial expansion), OBS-01 (partial).
- **Roadmap Exit Evidence:** SQLite, raw queries, retention, coverage, restoration and durable positions. Use a small load fixture before full Benchmark provider exists. Measure storage and query feasibility before expanding history. Revise adapter if required.

### 2. Specification Sections
- `docs/specification/history.md#persistence-contract`
- `docs/specification/history.md#queries`
- `docs/specification/history.md#coverage-and-recovery`
- `docs/specification/history.md#retention-and-export`
- `docs/specification/contracts.md#processing-order`

### 3. Components Touched
- `Moav.Infrastructure.Sqlite` (new project implementation)
- `Moav.Application` (persistence ports integration)
- `Moav.Gateway` (wire up sqlite storage DI)
- Storage & integration tests (`tests/Moav.Application.Tests`)
- Load test harness / benchmark script (`scripts/`)

### 4. Dependencies & Open Questions
- **Dependencies:** Relies on M2 domain rules, valid fixtures, and ingestion ordering invariants.
- **Open Questions & Ambiguities:** SQLite performance tuning for concurrent WAL writes under sustained 7,500 observation/s throughput and exact index structures for time/occurrence sorting.

---

## Milestone M4 · Historical Investigation, Aggregation, Export & Delivery Modes

### 1. Requirements & Roadmap Exit Evidence
- **Requirements Satisfied:** HIS-01 (Q62–67), HIS-02 (Q68–74), STO-02 (Q58–61), API-01 (REST parts), SUB-01 (parts), REC-01 (parts), COV-01 (Q251–253).
- **Roadmap Exit Evidence:** Aggregation, export, pagination, filtering, mode-specific delivery, gaps and recovery verified in both SDKs.

### 2. Specification Sections
- `docs/specification/history.md#queries`
- `docs/specification/history.md#retention-and-export`
- `docs/specification/api.md#rest-under-api-v1`
- `docs/specification/api.md#signalr-hubs-v1-communication`
- `docs/specification/api.md#recovery`

### 3. Components Touched
- `Moav.Infrastructure.Sqlite`
- `Moav.Application`
- `Moav.Gateway` (REST controllers for history, export, queries)
- `Moav.Client` & `@moav/client` (SDK query and recovery methods)

### 4. Dependencies & Open Questions
- **Dependencies:** Relies on M3 SQLite persistence and reliable batch transactions.
- **Open Questions & Ambiguities:** Cursor pagination edge cases across time-zone boundaries and streaming ZIP/NDJSON export memory bounding under heavy query sets.

---

## Milestone M5 · Durable Request Lifecycle & Operations

### 1. Requirements & Roadmap Exit Evidence
- **Requirements Satisfied:** OPS-01 (Q97–105), OPS-02 (Q106–114), OPS-03 (Q115–120).
- **Roadmap Exit Evidence:** Durable request lifecycle, schema validation, progress, deduplication, deadline and crash tests.

### 2. Specification Sections
- `docs/specification/requests.md#admission-and-idempotency`
- `docs/specification/requests.md#transitions`
- `docs/specification/api.md#rest-under-api-v1` (request endpoints)

### 3. Components Touched
- `Moav.Application` (request worker pool, dispatcher, state machine)
- `Moav.Infrastructure.Sqlite` (`requests.db` ledger)
- `Moav.Gateway` (request submission, cancellation, event streaming endpoints)
- `Moav.Client` & `@moav/client` (operation execution and request watching bindings)

### 4. Dependencies & Open Questions
- **Dependencies:** Relies on M3/M4 storage architecture and reliable transaction handling.
- **Open Questions & Ambiguities:** Race conditions between client cancellation requests and background execution worker slots when providers ignore cancellation tokens.

---

## Milestone M6 · Packaging, SDK Parity & Reference BFF

### 1. Requirements & Roadmap Exit Evidence
- **Requirements Satisfied:** SDK-01 (Q121–130), SDK-02 (Q131–139), PKG-01 (Q140–142), BFF-01 (Q160–169 parts).
- **Roadmap Exit Evidence:** Installable packages, isolated examples, reference BFF and shared subscription verification.

### 2. Specification Sections
- `docs/specification/sdk.md#sdk-and-consumer-contracts`
- `docs/specification/sdk.md#reference-consumers`
- `docs/architecture/overview.md`

### 3. Components Touched
- `Moav.Client` (NuGet packaging & docs)
- `@moav/client` (npm package build & publishing setup)
- `examples/` (`examples/Moav.Examples.Bff`, `examples/dotnet`, `examples/typescript`)
- `Moav.Gateway`
- CI packaging scripts

### 4. Dependencies & Open Questions
- **Dependencies:** Relies on M4 (API/SignalR) and M5 (Requests).
- **Open Questions & Ambiguities:** Strict Node 20/24 compatibility matrix validation across npm workspaces and local NuGet package feed verification without publishing.

---

## Milestone M7 · Full Simulation, Three Sources & Benchmarking

### 1. Requirements & Roadmap Exit Evidence
- **Requirements Satisfied:** PRV-01 (Q35–40), DEMO-01 (parts), SIM-01 (Q170–178), SIM-02 (Q179–187), REL-01 (parts).
- **Roadmap Exit Evidence:** Real synthetic A, B and station standalone and combined. Finish deterministic scenarios, Benchmark provider and source-isolation walkthrough.

### 2. Specification Sections
- `docs/specification/simulation.md#three-independently-discoverable-sources`
- `docs/specification/simulation.md#composition-rules`
- `docs/specification/simulation.md#repeatability`
- `docs/specification/simulation.md#anomaly-tests`
- `docs/decisions/README.md#adr-004`

### 3. Components Touched
- `providers/Moav.Simulation`
- `providers/Moav.Provider.SyntheticUavA`
- `providers/Moav.Provider.SyntheticUavB` (full implementation)
- `providers/Moav.Provider.GroundStation` (full implementation)
- `providers/Moav.Provider.Demo` (combined composition root)
- `providers/Moav.Provider.Benchmark` (performance load generator)
- `Moav.Application` & `Moav.Gateway`

### 4. Dependencies & Open Questions
- **Dependencies:** Relies on M2 domain rules/fixtures and M6 packaging/SDK stability.
- **Open Questions & Ambiguities:** Fairness and queue isolation under adversarial generator stalls in the combined demo provider.

---

## Milestone M8 · End-to-End Workflows & UI Integration

### 1. Requirements & Roadmap Exit Evidence
- **Requirements Satisfied:** APP-01 (Q143–152), APP-02 (Q153–159), DEMO-01 (Q259–260 and final scope).
- **Roadmap Exit Evidence:** Complete direct demonstration, cross-source investigation and seven end-to-end workflows with capability-based behavior.

### 2. Specification Sections
- `docs/specification/simulation.md#three-source-acceptance-walkthrough`
- `docs/specification/sdk.md#reference-consumers`
- `docs/specification/verification.md#seven-acceptance-workflows`

### 3. Components Touched
- `apps/demo` (Vue 3 reference application)
- `@moav/client`
- `Moav.Gateway`
- Playwright E2E test suites (`apps/demo/e2e/`)

### 4. Dependencies & Open Questions
- **Dependencies:** Relies on M7 (three sources active) and M6 (SDK).
- **Open Questions & Ambiguities:** Browser memory management and DOM rendering performance when plotting 20 concurrent numeric streams at high frequency in Vue/Pinia.

---

## Milestone M9 · Hardening, Aspire, Compose, CI & Endurance

### 1. Requirements & Roadmap Exit Evidence
- **Requirements Satisfied:** DEP-01 (Q188–194), TEL-01 (Q195–203), ENV-01 (Q204–210), TST-01 (Q211–219), TST-02 (Q220–226), CI-01 (Q227–230), ARC-01 (Q254–258).
- **Roadmap Exit Evidence:** Compose, CI, benchmarks, endurance, failure recovery, conformance and documentation. Verify clean installations before V1 release.

### 2. Specification Sections
- `docs/specification/operations.md#development-modes`
- `docs/specification/operations.md#configuration-and-startup`
- `docs/specification/operations.md#resource-ceilings`
- `docs/specification/operations.md#evidence-and-degradation`
- `docs/specification/verification.md`

### 3. Components Touched
- `Moav.AppHost` & `Moav.ServiceDefaults`
- Docker Compose configuration (`deploy/` or root)
- GitHub Actions CI workflows (`.github/workflows/ci.yml`)
- Verification scripts (`scripts/verify.ps1`, `scripts/verify.sh`, `scripts/smoke.*`)
- Benchmarks and endurance harnesses

### 4. Dependencies & Open Questions
- **Dependencies:** Relies on all prior milestones (M1–M8).
- **Open Questions & Ambiguities:** Cross-platform container execution stability (Ubuntu vs Windows container runner differences for OTLP and SQLite volume mounts).

---

## Full Demo (M8) UI Needs

Per `docs/specification/simulation.md#three-source-acceptance-walkthrough`, `docs/specification/sdk.md#reference-consumers`, and `docs/specification/verification.md#seven-acceptance-workflows`, the Vue reference application (`apps/demo/`) must support and demonstrate:

1. **Direct Discovery & Multi-Source Tree (`apps/demo/src/`):**
   - Discover all three origin providers (`demo.uav-a`, `demo.uav-b`, `demo.station`) in a single catalog view without preconfigured report IDs.
   - Navigate entities (`unit-a`, `unit-b`, `desk-1`) and their owned reports (`a.overview`, `b.inspection`, `station.activity`) and nested signals.

2. **Live Multi-Stream Subscription & Comparison:**
   - Plot/compare up to 20 numeric streams concurrently across sources (e.g., matching fictional units like `/sampleLevel`, `/summary/score`, `/queueDepth`) with original units, quality indicators, and timestamps.
   - Display initial snapshots, live updates via SignalR batches, delivery mode indicators, and visible gap/discontinuity alerts.

3. **Historical Investigation & Drill-Down:**
   - Select historical time intervals (`[from, to)`), query raw or aggregated observations, view state transitions for booleans/enums, drill down to parent reports across revisions, and trigger export bundles.

4. **Operation Submission & Request Tracking:**
   - Discover available operations from catalog descriptors, fill schema-aware structured JSON inputs (without JSONForms), submit requests, observe durable acceptance (`202 Accepted` with `requestId`), and track lifecycle transitions (`Running`, `Succeeded`, `Failed`, `Cancelled`) with progress updates and event logs.

5. **Failure Injection, Interruption & Recovery:**
   - Provide UI controls to interact with simulation controls (pause, reset, scenario changes) and observe source-specific health/activity degradation (e.g., interrupting source B while A and station continue).
   - Verify client disconnection, automatic reconnection, handle revalidation, and historical backfill recovery with explicit gap reporting.

6. **BFF vs Direct Modes & Conformance:**
   - Run against either a direct gateway connection or through the reference ASP.NET Core BFF, demonstrating isolated consumer queues, upstream health monitoring, and downstream session management.
