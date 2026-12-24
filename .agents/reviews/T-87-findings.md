### H1. The operations catalog silently rejects every synthetic UAV A report

**Confirmed reported issue (a).**

**Location:** `contracts/fixtures/requests/operations-catalog.json:94–98`, `providers/Moav.Provider.SyntheticUavA/EntityGenerator.cs:88`, `src/Moav.Application/Ingestion/IngestionProcessor.cs:155,382–387`

The generator always emits `readings.y`. The operations catalog declares only `readings.x` and forbids additional properties. Consequently, every generated report fails schema validation.

The gateway still reaches readiness. Rejections increment a metric and enter an in-memory diagnostic buffer, but produce no rejection log. Operations can succeed while current observations and history remain empty.

The M6 example catalog includes `y`, masking the problem in the isolated examples. It also changes the schema definition while retaining the same `a.overview` schema ID and version.

**Minimal fix:** Align the catalogs with the generator, preserve immutable schema versioning, and add a rate-limited rejection warning. Add an integration test using the actual operations catalog that requires a generated report to reach current state and history.

### H2. Readiness returns HTTP 200 when required databases cannot open

**Confirmed reported issue (b).**

**Location:** `src/Moav.Gateway/Health/ProviderReadinessCheck.cs:15–21`, `src/Moav.ServiceDefaults/ServiceDefaultsExtensions.cs:119–123`, `src/Moav.Gateway/Runtime/ProviderHostedService.cs:257–283`

History initialization catches database failures and continues. Request initialization similarly permits background retries. Both failure states produce `Degraded`, which the current ASP.NET Core health-check configuration returns as HTTP 200.

A gateway with an unreadable history database can therefore accept live observations without recording them. A gateway with an unusable request ledger passes readiness while request APIs return 503.

`tests/Moav.Gateway.Tests/Requests/Hosting/RequestHostingTests.cs:74–78` explicitly asserts this behavior. `scripts/m6-example-host.mjs:66–68` accepts any successful HTTP response as ready.

This conflicts with the initialized-core readiness requirement in `docs/specification/operations.md:13–16`.

**Minimal fix:** Distinguish failed initialization of enabled storage from ordinary operational degradation. Return unhealthy readiness until required stores initialize successfully, preserve liveness and independent live functionality, and update the readiness tests and smoke harness.

### M5. Provider conformance accepts an entity on a source-scoped report

**Location:** `src/Moav.Provider.Testing/ReportConformance.cs:48–57`, `src/Moav.Application/Ingestion/IngestionProcessor.cs:121–130`

The conformance checker verifies that entity-scoped reports provide an entity. For a supplied entity, it checks only that the entity exists.

A provider can attach a valid entity to a source-scoped report and pass this public conformance check. The gateway rejects the same report during ingestion.

**Minimal fix:** Reject a non-null entity whenever `EntityScoped` is false. Add a deliberately invalid provider test asserting the diagnostic and gateway agreement.

### M6. A misbehaving provider can hang the conformance suite despite its timeout

**Location:** `src/Moav.Provider.Testing/ProviderConformance.cs:415–435`

`DrainAsync` repeatedly calls `Task.WhenAny(pending, deadline)`. A provider that ignores cancellation and continuously returns synchronously completed reads leaves both tasks completed once the deadline expires. The first completed argument can keep winning indefinitely.

The existing ignored-cancellation test covers a pending read, leaving this continuously producing case uncovered.

**Minimal fix:** Check cancellation and deadline expiration explicitly on every iteration before accepting another completed read. Add a provider that produces synchronously without honoring cancellation.

### L1. Simulation step requests can report success while silently discarding work

**Location:** `providers/Moav.Simulation/Scheduling/SimulationScheduler.cs:163–176`, `providers/Moav.Simulation/Control/SimulationController.cs:116–119`

The scheduler clamps pending steps to 10,000 and returns success. The controller translates that into `Applied`.

While paused, 101 consecutive requests for 100 steps can all report success while only 10,000 events are released. The final 100 requested events disappear.

This is in the T-79 simulation change included in the requested commit range, outside the M6 task set.

**Minimal fix:** Reject requests that exceed remaining capacity or return the actual accepted count. Test saturation and subsequent draining.

