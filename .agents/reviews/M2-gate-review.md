## Critical

No critical findings identified.

## High

### H1. Synthetic session resets are only wired into the tests

`src/Moav.Application/Ingestion/ReportPump.cs:21` · `tests/Moav.Provider.Conformance.Tests/Integration/Pipeline.cs:197`

The real pump never sets `SyntheticSessionGeneration`. The integration harness adds it manually after reading from the ingestion channel.

**Failure scenario:** B restarts with a new session and rewound source time. Through the normal ingestion pipeline, its new observations remain out of order until its clock catches up. Delayed observations from the retired session can still become current. The T-28 test passes because it supplies information absent from the actual pipeline.

**Minimal fix:** Introduce a trusted, origin-scoped session transition input at admission. Exercise it through the real pump without modifying admitted reports in the test harness. This does not require implementing the M7 providers.

### H2. Cancelled shutdown leaves a permanently inert adapter

`providers/Moav.Provider.Demo/DemoProvider.cs:84–87,107–112`

`StopAsync` disposes the running merge and replaces it before successfully stopping the children or changing the lifecycle state.

**Failure scenario:** Start the adapter, then call `StopAsync` with an already-cancelled token. A child throws `OperationCanceledException`. The adapter remains marked `Started`, but its replacement merge has no workers. A subsequent `StartAsync` returns successfully and readers wait indefinitely.

**Minimal fix:** Check cancellation before destructive lifecycle transitions. Represent an interrupted stop explicitly and ensure restart either completes cleanup or fails deterministically.

### H3. Concurrent lifecycle calls can orphan merge workers

`providers/Moav.Provider.Demo/DemoProvider.cs:80–112` · `providers/Moav.Provider.Demo/FairMerge.cs:26–27`

Lifecycle transitions are unsynchronized, and `FairMerge.Start` replaces its worker array without guarding against another start.

**Failure scenario:** Two callers enter `StartAsync` before either finishes starting the children. Both create three pumps. The second overwrites the first worker array, violating the single-reader and single-writer assumptions. Concurrent dequeue reservation can then make the unchecked `TryWrite` fail, silently losing a report. Disposal only explicitly joins the retained worker array.

A concurrent release can also finish while an earlier start is suspended, allowing that start to resume against disposed resources.

**Minimal fix:** Serialize lifecycle transitions, make concurrent starts await the same operation, and prevent a merge instance from starting twice. Check the result of queue writes.

### H4. Shutdown can exceed its deadline indefinitely

`providers/Moav.Provider.Demo/DemoProvider.cs:107,125` · `providers/Moav.Provider.Demo/FairMerge.cs:94–99`

The merge unconditionally awaits every worker before releasing child providers. The caller's shutdown token does not bound this wait.

**Failure scenario:** B's enumerator enters asynchronous cleanup that waits for a resource released by its lifecycle owner. `ReleaseAsync` waits for the enumerator, while the child's release is never reached. A and station resources remain held after the shutdown deadline.

This contradicts `src/Moav.Provider.Abstractions/Ports.cs:38–40`.

**Minimal fix:** Make merge shutdown deadline-aware, release child resources even when graceful joining expires, and retain observation of unfinished worker tasks. Add a deliberately gated enumerator-disposal test.

### H5. Combined catalog revisions can collide

`providers/Moav.Provider.Demo/CombinedCatalog.cs:78`

The combined revision is a `+`-joined list of arbitrary standalone catalog revisions. There is no escaping, length framing or inclusion of origin identity.

**Failure scenario:** Revisions `["a+b","c","d"]` and `["a","b+c","d"]` both produce `a+b+c+d`. Both are accepted. A client caching by deployment and revision can reuse the wrong catalog, and historical observations cannot reliably resolve their original source revision.

**Minimal fix:** Derive the combined revision from an unambiguous canonical representation of the ordered roles, provider IDs, catalog revisions and source revisions. Add collision and changed-origin regression cases.

### H6. Compatibility permits mutation of immutable schema references

`src/Moav.Domain/Catalog/CatalogCompatibility.cs:17–42`

The compatibility check compares reports and signals but never compares schema definitions.

**Failure scenario:** A previous manifest defines a schema with an optional field. A candidate makes it mandatory while retaining the same schema ID and version. Both catalogs compile independently, and compilation with `previous` accepts the replacement. Historical reports now refer to an immutable schema identity with two different definitions.

This violates the immutable schema requirement in `docs/specification/contracts.md:5`.

**Minimal fix:** When both manifests contain definitions, compare intersecting `(schemaId, version)` keys structurally and reject changed definitions under existing keys. Require a new schema version.

## Medium

### M1. An unannounced session can poison its subsequent confirmed start

`src/Moav.Application/Ingestion/IngestionProcessor.cs:178` · `src/Moav.Application/Live/LiveState.cs:127–140`

Duplicate tracking runs before session fencing, and a duplicate cannot establish a new session.

**Failure scenario:** Session A is established. An early report from B arrives without confirmation and is correctly fenced, but its identity enters the duplicate window. The trusted controller then confirms B using that same first report. It is classified as a duplicate, so the session transition is ignored. Subsequent ordinary B observations remain fenced.

**Minimal fix:** Separate trusted session advancement from observation eligibility. A validated newer generation must establish the session even when its associated occurrence is already known. Preserve duplicate suppression for the measurement itself.

### M2. Impossible fixed indices still pass catalog compilation

`src/Moav.Application/Catalog/SchemaPathChecker.cs:427–448`

The preceding-index check detects literal `false` and direct reference chains to `false`, but misses equivalent prohibitions expressed through supported combinators.

**Failure scenario:** A schema contains:

```json
{
  "type": "array",
  "prefixItems": [
    { "allOf": [false] },
    { "type": "integer" }
  ]
}
```

A signal targeting index `1` passes the new check. No schema-valid array can contain that element because index `0` is forbidden. The published signal will always be absent.

**Minimal fix:** Extend the bounded preceding-item impossibility check to supported conjunctions and `$ref` siblings. Add the example above to the T-23 negative fixtures.

### M3. A failed source stream cannot recover independently

`providers/Moav.Provider.Demo/FairMerge.cs:50–60` · `providers/Moav.Provider.Demo/DemoProvider.cs:51–56`

An unexpected stream completion or exception permanently terminates its pump and installs a sticky fault. Only stopping the entire adapter clears it.

**Failure scenario:** B's iterator terminates during a recoverable interruption. B reconnects and reports healthy, but the combined adapter continues exposing the cached fault and never reads B again. Recovering through the available lifecycle resets A and station too.

`tests/Moav.Provider.Conformance.Tests/Composition/FailureTests.cs:24–57` proves isolation immediately after failure. The recovery test exercises a health transition while the original iterator remains alive.

**Minimal fix:** Support controlled restart of the affected source pump, clearing its fault after successful recovery. Test an actual stream termination followed by recovery while preserving both healthy sessions.

### M4. Source attribution depends on mutable health metadata

`providers/Moav.Provider.Demo/FairMerge.cs:32–43` · `providers/Moav.Provider.Demo/DemoProvider.cs:42–55`

The merge derives the expected origin from the current health snapshot again at startup, instead of retaining the identity validated during catalog composition. The initial `Single()` call is also outside the worker's exception handler.

**Failure scenario:** B publishes correct catalog metadata, then exposes an empty or malformed health snapshot during initialization. Its worker faults before entering the handler. The adapter can report successful startup with a dead worker, and health reads or shutdown can subsequently throw. A changed health origin can also defeat the intended origin check.

**Minimal fix:** Bind each role to its validated catalog origin once. Validate subsequent health snapshots against that binding and convert malformed snapshots into bounded, source-local fault diagnostics.

### M5. Invalid payload property names can terminate ordered ingestion

`src/Moav.Application/Ingestion/IngestionProcessor.cs:295–297`

The new fingerprint implementation materializes every property name while sorting it. `JsonElement` can retain escaped, unpaired UTF-16 surrogates that throw when decoded through `JsonProperty.Name`.

**Failure scenario:** A permissive schema accepts an otherwise valid report containing an undeclared property named `"\uD800"` and a nonempty observation ID. Fingerprinting attempts to decode the name and throws. `RunAsync` has no per-report exception boundary, so later valid admissions stop being processed.

**Minimal fix:** Validate JSON string decoding before duplicate tracking and convert malformed data into a bounded rejection. Add a malformed-property case followed by a valid report through `RunAsync`.

### M6. The saturation test does not exercise a concurrent snapshot commit

`tests/Moav.Provider.Conformance.Tests/Integration/IngestionTests.cs:258–278`

The test blocks snapshot capture and fills the ingestion queue, but does not start processing the next admission until after snapshot capture has been released and the subscription has completed.

**Failure scenario:** A regression introduces a window between snapshot creation and subscription registration during which a concurrent commit can disappear. This integration test still passes because no commit is attempted inside that window.

Existing Application tests provide separate snapshot-race coverage, but this test does not establish the combined saturation and snapshot-boundary evidence requested by T-28.

**Minimal fix:** Start a gated processor operation while snapshot capture is held, establish that it has reached the commit boundary, then release capture and verify exactly-once delivery across that boundary.

### M7. Standalone provider conformance misses stop-before-start

`tests/Moav.Provider.Conformance.Tests/Fakes/ControlledSource.cs:143–155` · `tests/Moav.Provider.Conformance.Tests/Composition/ContractTests.cs:60–69`

The standalone fake only completes its channel on stop when a session exists or disposal is underway.

**Failure scenario:** Initialize a standalone fake, attach a pending reader, then stop before starting production. Health changes to stopped, but the pending reader remains blocked. The combined adapter passes its dedicated test because its merge closes independently.

The real SyntheticUavA implementation also returns early in this situation at `providers/Moav.Provider.SyntheticUavA/SyntheticUavAProvider.cs:205`.

**Minimal fix:** Establish consistent pre-start stop semantics and wake attached readers. Run the same applicable lifecycle case against all three fakes, SyntheticUavA and the combined adapter, as required by composition rule 6.

## Low

### L1. Wildcard rejection also rejects valid local schema references

`src/Moav.Domain/Extraction/JsonPointer.cs:52` · `src/Moav.Application/Catalog/SchemaPathChecker.cs:54`

The wildcard restriction was added to the shared JSON Pointer parser, which also resolves schema references.

**Failure scenario:** A schema declares a literal `$defs` member named `*` and references it through `#/$defs/*`. This is a valid local JSON Pointer reference, but catalog preparation rejects it as unresolved.

**Minimal fix:** Apply the wildcard prohibition specifically to signal value and timestamp extraction paths. Preserve ordinary JSON Pointer semantics for schema references.

### L2. Combined catalog immutability evidence is weaker than standalone evidence

`tests/Moav.Provider.Conformance.Tests/Composition/ContractTests.cs:113–153` · `tests/Moav.Provider.Conformance.Tests/Standalone/ProviderTests.cs:79–99`

The combined test compares serialized metadata before and after normal operation. The standalone suite additionally attempts collection mutation.

**Failure scenario:** A future combined adapter exposes mutable descriptor collections that remain untouched during normal operation. Its immutability test still passes, while consumers could alter the supposedly published catalog.

**Minimal fix:** Extract and reuse the standalone collection-mutation assertions against the combined catalog, including nested descriptor collections.

---

**M2 exit verdict: NOT READY** — Session-transition evidence bypasses the actual admission path, lifecycle failures can strand readers or workers, and catalog revision and schema identity protections remain incomplete. These affect CAT-01, OBS-02 and the provider-conformance evidence required before storage design freezes.

This was a read-only static review of the requested commit range. No files were edited and no test suites were executed.