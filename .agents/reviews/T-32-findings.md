### H1. Synthetic session resets are only wired into the tests

`src/Moav.Application/Ingestion/ReportPump.cs:21` · `tests/Moav.Provider.Conformance.Tests/Integration/Pipeline.cs:197`

The real pump never sets `SyntheticSessionGeneration`. The integration harness adds it manually after reading from the ingestion channel.

**Failure scenario:** B restarts with a new session and rewound source time. Through the normal ingestion pipeline, its new observations remain out of order until its clock catches up. Delayed observations from the retired session can still become current. The T-28 test passes because it supplies information absent from the actual pipeline.

**Minimal fix:** Introduce a trusted, origin-scoped session transition input at admission. Exercise it through the real pump without modifying admitted reports in the test harness. This does not require implementing the M7 providers.

### M1. An unannounced session can poison its subsequent confirmed start

`src/Moav.Application/Ingestion/IngestionProcessor.cs:178` · `src/Moav.Application/Live/LiveState.cs:127–140`

Duplicate tracking runs before session fencing, and a duplicate cannot establish a new session.

**Failure scenario:** Session A is established. An early report from B arrives without confirmation and is correctly fenced, but its identity enters the duplicate window. The trusted controller then confirms B using that same first report. It is classified as a duplicate, so the session transition is ignored. Subsequent ordinary B observations remain fenced.

**Minimal fix:** Separate trusted session advancement from observation eligibility. A validated newer generation must establish the session even when its associated occurrence is already known. Preserve duplicate suppression for the measurement itself.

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

