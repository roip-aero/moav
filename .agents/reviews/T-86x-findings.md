### H5. The required source-isolation walkthrough is still missing

**Location:** `tests/Moav.Provider.Conformance.Tests/Composition/IsolationTests.cs:50–106`, `tests/Moav.Gateway.Tests/Composition/ProviderStartupTests.cs:37–78`, `docs/implementation/roadmap.md:66`

The new tests establish provider-level isolation and gateway startup. They do not establish the complete consumer-visible isolation required by `simulation.md#three-source-acceptance-walkthrough`.

**Failure scenario:** B stops producing while A and the station continue, but an SDK retains stale B freshness, resolves a parent against the wrong origin, or duplicates a current update during recovery. The existing provider isolation and startup tests can all pass.

The missing evidence includes discovery without preconfigured report IDs, simultaneous SDK signal and report subscriptions, parent provenance, B interruption and recovery, history reconciliation, two downstream BFF consumers, and standalone restart with preserved history.

**Minimal fix:** Implement the real-gateway walkthrough with history enabled in both SDKs and the BFF. The repository explicitly assigns this evidence to T-86 at `.agents/TASKS.json:4004–4008`. It remains an M7 exit obligation even though T-86 implementation is outside this review’s code scope.

### H6. The anomaly tests do not establish the required gateway outcomes

**Location:** `tests/Moav.Provider.SyntheticUavB.Tests/AnomalyTests.cs:11–58`, `tests/Moav.Provider.Conformance.Tests/Integration/RealIngestionTests.cs:22–102`

The provider tests inspect generated JSON, IDs, ordering and counters. The real ingestion tests cover ordinary backlog and session reset. Together they leave the complete anomaly acceptance matrix unproven.

**Failure scenario:** A duplicate reaches the gateway twice and incorrectly refreshes current state, or a malformed report partially updates valid sibling signals. The provider tests still pass because the generated payloads and production counters are correct.

SIM-02 requires independently observed gateway outcomes, including atomic rejection, freshness, fallback flags, preserved late occurrences, unavailable or flagged measurements, and bounded slow-consumer behavior.

**Minimal fix:** Add a table-driven real-provider gateway test covering every `simulation.md#anomaly-tests` row. Compare synthetic counts with gateway diagnostics, current state and stored occurrences. This remaining gate work is recorded at `.agents/TASKS.json:4009`.

### M6. The bounded-backlog test can pass before producers have encountered backpressure

**Location:** `tests/Moav.Provider.Conformance.Tests/Composition/IsolationTests.cs:109–133`

The test advances fake time 100 times and immediately checks that every attempted count is between zero and the calculated bound. There is no synchronization establishing that production has reached the full queues.

**Failure scenario:** Producer continuations have not yet run when counts are sampled. Zero attempts satisfy the assertion, even if a regression allows unbounded production once the continuations execute. The subsequent read loop verifies ordering after consumption has resumed.

**Minimal fix:** Wait for every producer to reach a known blocked state, advance additional logical time without reading, and verify stable bounded counts before draining. Require a positive lower bound and check recovery afterward.

