# Verification and release evidence

All figures are acceptance targets, not results. For measured results, including the targets that were missed, see the [M9 performance evidence](../implementation/evidence/m9/performance/README.md). Use entirely synthetic workloads. Record build, machine, dataset revision, seed, rate distribution, SDK modes, concurrency, storage settings, actual offered and admitted rates, drops, percentile method and raw results. Report backpressure explicitly so reduced generation cannot be counted as success.

## Workloads

Start with four logical gateway cores, 2 GiB gateway memory budget, local SSD, at least 16 GiB host memory and provisional 10 GiB historical budget. One gateway and in-process Benchmark provider. Measure with external export disabled and repeat with telemetry export enabled.

| Parameter | Target |
| --- | --- |
| Catalog | 100 report definitions, 5,000 discoverable signals |
| Sustained aggregate | 300 reports/s and 7,500 extracted observations/s, 25 per received report on average |
| Peak | 1,500 reports/s and 37,500 observations/s for 10 seconds |
| One hour | 1,080,000 reports and 27,000,000 signal observations |
| Interactive profile | 15 concurrent clients × 200 streams, up to 20 plotted per client |
| Backend profile | Five clients × 2,000 streams with mixed policies including every observation |
| Mixed profile | Run both groups together, recording overlaps and egress rates |

The rates are gateway totals. For a reproducible fixture use 50 reports with 25 signals each at 5/s and 50 reports with 75 descriptors each at 1/s, cycling 25 present optional fields per slow report. This gives 300 reports/s and 7,500 present samples/s. Record absent fields separately from measurements.

| Measurement | p95 target |
| --- | --- |
| Admission to SDK receipt during concurrent queries | Under 250 ms |
| Normal admission to historical commit | Under 2 s |
| Current query for 200 signals | Under 100 ms |
| Raw page of 10,000 observations | Under 500 ms |
| 20 series over one hour, 500 buckets each | Under 2 s |
| Parent report lookup | Under 200 ms |

Measure server and client timings separately with a consistent clock basis. Test sustained traffic, burst recovery and deliberate overload separately. Require bounded resources and visible degradation on overload. Run 15-minute smoke, two-hour retention and eight-hour release endurance tests. Check memory, GC, worker counts, subscriptions, file growth including WAL, latency, gaps and backlog trends. No unexplained loss under the supported workload.

## Test suites

- Drive domain behavior with failing examples first, then implementation and refactoring. Use xUnit, handwritten fakes, controlled time and deterministic barriers. Use real SQLite and serialization at adapter boundaries. Use WebApplicationFactory for API integration and real local connections for transport behavior.
- Exercise shared fixtures through xUnit and Vitest for Unicode, nested/empty structures, numeric extremes, decimals, timestamps, unknown optional fields, nulls, missing fields, flags, errors, versions, request outcomes and recovery. Run provider conformance standalone and combined.
- Use Aspire.Hosting.Testing for cross-process discovery, BFF health, trace propagation and restart. Verify in-memory telemetry, bounded labels and unavailable collector behavior. Use Playwright for user workflows.
- Inject process failure during storage transaction, after durable admission, during dispatch or cancellation, retention and catalog initialization. Assert no partial batches or unintended reexecution. Race duplicate submissions, subscription updates, snapshot capture, cancellation, timeout, disposal, metadata refresh and concurrent paging using controlled synchronization.
- Enforce dependency direction, public API and OpenAPI compatibility, SignalR envelopes, schema semantics, strict TS imports and clean package installs. Use BenchmarkDotNet for hot paths plus storage, gateway and distributed workload harnesses.
- Target branch coverage of 90% for domain, ordering, quality and request lifecycle, 85% for SDK core and recovery, 80% for application services. Verify every lifecycle transition. Test concrete infrastructure by integration. Exclude generated code.

## Seven acceptance workflows

1. Discover, subscribe, verify snapshot and live values, then release all interests across the [three-source demo](simulation.md).
2. Compare sources over a historical interval, zoom to raw observations, inspect the original report and export with coverage.
3. Inject repeated, invalid and late observations. Compare eligibility, raw history, quality and diagnostics.
4. Discover an operation, validate JSON, observe durable acceptance and terminal result. Repeat for rejection, cancellation, timeout and invalid output.
5. Interrupt one source, then the client connection. Restore independently and verify backfill, explicit gaps and authoritative request state.
6. Restart with each standalone provider without consumer changes. Verify different metadata, typed mismatch handling and supported operations.
7. Saturate one consumer during a burst. Verify others, bounded resources, telemetry and recovery. Repeat through a shared BFF with independent downstream cancellation.

Clean checkout release checks must restore, build, test, run Aspire and Compose, consume both packaged SDKs from isolated examples, exercise BFF and provider changes, and reproduce documentation without private infrastructure.
