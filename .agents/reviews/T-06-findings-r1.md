- **`src/Moav.Application/Catalog/CatalogCompiler.cs`** — Catalog validation checks pointer syntax only. Impossible paths through scalar properties, invalid fixed array indices, incompatible logical types, mismatched enum sets and incompatible nullability can pass readiness. Resolve both `valuePath` and `timestampPath` against the owning schema during compilation and reject incompatible descriptors. Add negative catalog tests for each case.

- **`src/Moav.Application/Ingestion/IngestionProcessor.cs`** — Gateway fields are stamped after dequeue, contrary to `contracts.md` processing steps 1–2. Queue delays therefore distort receipt time, freshness and fallback ordering. Stamp an immutable gateway-owned envelope at admission, preserve admission order through the channel, and test delayed consumption with `FakeTimeProvider`.

- **`src/Moav.Application/Ingestion/IngestionProcessor.cs`** — Extraction unconditionally assigns `Validity.Valid` and silently falls back to report time when a present signal timestamp cannot be parsed. Enforce logical wire types, numeric bounds and timestamp validity before mutating the duplicate window or committing state. Test that malformed values reject the entire report without affecting subsequent duplicate detection.

- **`src/Moav.Application/Live/LiveState.cs`** — `Capture` computes freshness from `Latest.ReceivedTimestamp`, including optional absences. Repeated reports omitting a measurement can keep an old measurement fresh indefinitely. Track the last eligible measurement receipt separately, preserve it across absences, and add a fake-time test proving the measurement becomes stale despite continuing incomplete reports.

- **`src/Moav.Application/Live/LiveState.cs` and `src/Moav.Application/Live/SubscriptionQueue.cs`** — `Latest` routes observations even when `SignalStateCell.Offer` rejects them as late or duplicate. A late arrival can replace a newer queued value and roll back the subscriber’s displayed state. Route only applied state changes to `Latest`, retain occurrence delivery for `EveryObservation`, and test late and duplicate arrivals before draining.

- **`src/Moav.Application/Live/SubscriptionQueue.cs`** — `OnChange` is accepted but behaves identically to `EveryObservation`. Implement per-stream comparison of value, availability and relevant quality transitions, or explicitly reject unsupported delivery modes until implemented. Test repeated unchanged values and quality-only transitions.

- **`src/Moav.Application/Ingestion/IngestionDiagnostics.cs` and `src/Moav.Application/Ingestion/IngestionMetrics.cs`** — Only diagnostic detail is truncated. Arbitrarily long incoming identifiers remain retained, and unknown provider IDs become unrestricted metric labels. Bound retained identifier lengths, normalize unknown providers to a fixed metric label, and test oversized identifiers, ring eviction and label cardinality.

- **`src/Moav.Application/Ingestion/IngestionProcessor.cs` and `src/Moav.Application/Live/LiveState.cs`** — The processor constructs a report occurrence but commits only signal observations. Processing step 5 requires independently maintained eligible report and signal state. Add report state keyed by origin, entity and report ID, update it atomically alongside signal state, and test late reports, duplicates and reports declaring zero signals.

- **`tests/Moav.Application.Tests/LiveSubscriptionTests.cs`** — The required deterministic snapshot race test is missing. The named test processes the observation after `Subscribe` returns, while the stress test synchronizes only task startup. Introduce a deterministic barrier during snapshot capture, start the producer’s commit while capture is paused, then release capture and assert that the injected observation appears exactly once after W, with zero loss and no remaining registrations after unsubscribe.

## Notes (non-blocking)

- The bounded ingestion channel, cooperative backpressure, prepared pointer reuse and Domain/Application dependency direction satisfy their respective criteria.
- The binding orchestrator decisions defer solution registration and Gateway composition to separate work. Their absence from this diff is acceptable.
- Review was static and read-only. No files were modified or tests executed.