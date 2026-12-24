## Critical

No critical findings identified.

## High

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

### H3. The BFF can permanently skip recorder gaps and claim complete coverage

**Location:** `examples/Moav.Examples.Bff/Records/Collector.cs:49–59,72–87`, `examples/Moav.Examples.Bff/Records/RecordStore.cs:155–158`

The collector advances `ReceivedThrough` to the newest recovered report and commits that checkpoint before checking coverage. It then checks only the interval starting at that newly advanced timestamp.

Suppose the previous checkpoint covers 10:00, recording fails between 10:01 and 10:02, and the next successful poll retrieves a report from 10:03. The collector checks coverage from 10:03 onward. The earlier loss disappears from consideration permanently.

A crash between checkpoint commit and coverage inspection creates the same problem. Additionally, `Continuity.Unknown` with no explicit gaps can become `CollectionCoverage.Complete`.

The fake at `tests/Moav.Examples.Bff.Tests/Fakes/FakeHistory.cs:47,55–59` ignores the requested interval and returns every configured gap, concealing this defect.

**Minimal fix:** Persist a separate verified coverage boundary. Check from the previous boundary, commit coverage evidence alongside progress, and retain an unknown or pending state until continuity is established. Make the fake respect query intervals and test a gap followed by a successful report in the same poll.

### H4. Typed SDK consumers can receive observations under the wrong schema identity

**Location:** `src/Moav.Client/TypedClient.cs:49–51,69–71,218–227,277–281`, `packages/client/src/client.ts:670–678`, `packages/client/src/typed.ts:177–185`

The C# typed signal reader validates the active descriptor but does not verify the observation's catalog revision. Its subscription path can verify the current descriptor and then assign the older observation revision to that verification result. Both SDKs' typed report paths rely on the observation's numeric schema version without establishing its original schema identity.

A report previously using schema A version 1 can be restored after the active catalog switches to schema B version 1. Compatible JSON shapes can pass validation and reach a consumer expecting B, even though the observation was produced under A.

`src/Moav.Domain/Catalog/CatalogCompatibility.cs:32–44` permits this report descriptor change, and restoration preserves the original catalog revision.

This violates T-69 and T-70's schema identity and version verification requirements.

**Minimal fix:** Resolve descriptors against each observation's actual catalog revision, including `LastValid`. If that revision cannot be verified, return a schema mismatch or fault the typed handle before exposing the value. Never relabel a verification result with an unchecked revision.

### H5. TypeScript strict validation accepts payloads rejected by the gateway and C# SDK

**Location:** `packages/client/src/json-schema.ts:1–4`, `packages/client/test/json-schema.test.ts:128`, `src/Moav.Client/Internal/SchemaValidator.cs:62–63`

TypeScript treats `format` as an annotation. Its test explicitly accepts `"nonsense"` under `{"format":"date-time"}`.

The C# implementation asserts formats, and `tests/Moav.Client.Tests/SchemaValidatorTests.cs:58–90` compares its decisions with the gateway validator.

A TypeScript typed consumer using a structural runtime guard can therefore receive invalid timestamps or other format-constrained values that the C# SDK rejects.

**Minimal fix:** Implement the gateway's supported format assertions in TypeScript or reject unsupported assertion formats. Run the same positive and negative format fixtures through all three validators.

### H6. M6 packaging and isolated examples are absent from CI and the exit gate is unfinished

**Location:** `.github/workflows/ci.yml:27–51`, `scripts/verify.sh:14–24`, `scripts/workspaces.mjs:13–18`, `.agents/TASKS.json:3358–3402`

CI runs normal solution and workspace verification plus the existing smoke command. The BFF project and its tests receive solution coverage, but the standalone examples and M6 packaging workflow do not.

The following checks are missing from CI execution:

- `scripts/pack-m6.mjs` and packed-artifact verification.
- `scripts/m6-package-smoke.mjs`, including its isolation-negative suite.
- Installed-package Chromium consumption.
- `scripts/m6-bff-smoke.mjs`.
- Isolated Node 20 package consumption.

A broken npm export, missing NuGet dependency, uncompilable standalone example, or failing packaged browser consumer can therefore merge with green CI.

T-74 remains pending. Its unified verification wrappers and measured exit evidence are absent. `docs/implementation/requirements.md:106–111` still records pending or planned M6 requirements.

**Minimal fix:** Complete T-74 and invoke the unified gate from CI using Node 24 with Chromium installed and a separate Node 20 consumer executable. Require fresh artifacts and propagate every failed stage. Record measured results before closing M6.

## Medium

### M1. TypeScript cache can replace current state with a duplicate or late observation

**Location:** `packages/client/src/cache.ts:100–111`, `packages/client/src/subscription.ts:1153`

Cache writes compare ingestion sequence but do not exclude duplicate or out-of-order observations.

A genuinely newer measurement at sequence 100 can be replaced by an older source measurement arriving at sequence 101 with `outOfOrder` set. The cache reports the older value as fresh.

C# explicitly excludes these flags at `src/Moav.Client/SignalCache.cs:239–243`. Gateway eligibility rules also exclude them under `docs/specification/contracts.md:67–68`.

**Minimal fix:** Apply current-state eligibility rules before updating the TypeScript cache. Continue delivering the original observations to subscribers. Add shared duplicate and late-arrival cache fixtures.

### M2. TypeScript typed signals expose invalid and unknown-validity measurements

**Location:** `packages/client/src/client.ts:643–651`, `packages/client/src/typed.ts:145–149`, `src/Moav.Client/TypedClient.cs:134–138`

TypeScript treats a present value that satisfies its runtime guard as a typed value without checking its validity. C# requires `Validity.Valid`.

For example, a numeric measurement marked `invalid` can reach a TypeScript numeric consumer as a successful typed read, while the equivalent C# read throws validation failure.

**Minimal fix:** Align validity handling before invoking typed guards or exposing typed samples. Exercise present-invalid, present-unknown and invalid last-valid values through shared REST and subscription tests.

### M3. The BFF suppresses changed freshness after reconnection

**Location:** `examples/Moav.Examples.Bff/Downstream/LiveSession.cs:122–147`

On recovery, the BFF announces `Live` and queries current state. Its sequence-based deduplication drops a current observation when its session and sequence equal the last delivered observation.

During an outage, a previously good measurement can become stale without receiving a new sequence. The downstream consumer receives the restored live connection state but retains its previous good reading indefinitely.

Freshness is computed independently of sequence in `src/Moav.Application/Live/LiveState.cs:632–639`.

**Minimal fix:** Re-emit recovered current state when freshness or quality changes, even at the same sequence. Retain sequence deduplication for overlapping live batches.

### M4. The BFF retries permanently incompatible gateways indefinitely

**Location:** `examples/Moav.Examples.Bff/Hosting/BackgroundServices.cs:35–37,57`, `src/Moav.Client/CommunicationClient.cs:350–356`

The connector calls `ConnectAsync` for both disconnected and incompatible clients. Starting another attempt clears the SDK's incompatible state.

An unsupported gateway API major consequently causes repeated compatibility requests at the BFF retry interval. This defeats the permanent incompatibility stop required by `docs/specification/sdk.md:20`.

**Minimal fix:** Automatically reconnect only disconnected clients. Preserve incompatibility until explicit reset or configuration change. Test that compatibility request counts stop increasing.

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

### M7. Packaging cleanup can delete unrelated package artifacts

**Location:** `scripts/pack-m6.mjs:94–98`

The cleanup expression deletes every `Moav.*.nupkg` in the supplied output directory, although this command owns only four NuGet package IDs.

Running the packer against a shared local feed containing `Moav.CustomProvider.0.1.0.nupkg` deletes that unrelated package before verification begins. A subsequent build failure leaves it lost.

**Minimal fix:** Restrict cleanup to the four explicitly owned package IDs and the client tarball, or use a new dedicated staging directory and replace only verified outputs.

## Low

### L1. Simulation step requests can report success while silently discarding work

**Location:** `providers/Moav.Simulation/Scheduling/SimulationScheduler.cs:163–176`, `providers/Moav.Simulation/Control/SimulationController.cs:116–119`

The scheduler clamps pending steps to 10,000 and returns success. The controller translates that into `Applied`.

While paused, 101 consecutive requests for 100 steps can all report success while only 10,000 events are released. The final 100 requested events disappear.

This is in the T-79 simulation change included in the requested commit range, outside the M6 task set.

**Minimal fix:** Reject requests that exceed remaining capacity or return the actual accepted count. Test saturation and subsequent draining.

### L2. TypeScript cache ownership is lost before explicit handle disposal

**Location:** `packages/client/src/client.ts:1649–1651`, `packages/client/src/cache.ts:81–86`

Disconnect marks entries stale and removes their owner records. Subsequent disposal cannot identify and evict those interests.

Disconnecting, reconnecting without resubscribing, and disposing the original handle leaves its stale entries resident until cache eviction or client disposal. The existing disconnect test at `packages/client/test/cache.test.ts:181–190` does not exercise this disposal sequence.

**Minimal fix:** Retain enough stale ownership information to release entries on explicit disposal, while preserving stale reads during disconnection.

---

**M6 exit verdict: NOT READY** — Both reported gateway issues are confirmed. The BFF can conceal recording loss, typed SDK validation is inconsistent, and the mandatory packaging and isolated-consumer verification gate remains unfinished. This was a read-only static review. No files were edited, and tests or packaging commands were not executed.