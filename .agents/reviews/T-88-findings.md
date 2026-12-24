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

### L2. TypeScript cache ownership is lost before explicit handle disposal

**Location:** `packages/client/src/client.ts:1649–1651`, `packages/client/src/cache.ts:81–86`

Disconnect marks entries stale and removes their owner records. Subsequent disposal cannot identify and evict those interests.

Disconnecting, reconnecting without resubscribing, and disposing the original handle leaves its stale entries resident until cache eviction or client disposal. The existing disconnect test at `packages/client/test/cache.test.ts:181–190` does not exercise this disposal sequence.

**Minimal fix:** Retain enough stale ownership information to release entries on explicit disposal, while preserving stale reads during disconnection.

---

**M6 exit verdict: NOT READY** — Both reported gateway issues are confirmed. The BFF can conceal recording loss, typed SDK validation is inconsistent, and the mandatory packaging and isolated-consumer verification gate remains unfinished. This was a read-only static review. No files were edited, and tests or packaging commands were not executed.
