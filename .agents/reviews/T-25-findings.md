APPROVED

### Review Summary

Task T-25 implementation ("Build a reusable read-only provider conformance harness and three controlled sources") has been thoroughly reviewed against the task requirements, architectural context, and simulation specifications (`docs/specification/simulation.md`, PRV-01, CAT-01, SIM-01, OBS-02, SIM-02).

#### Findings & Compliance:
1. **Conformance Project Setup (`Moav.Provider.Conformance.Tests.csproj`)**:
   - Correctly targets `net10.0` (via SDK/Directory.Build.props) and xUnit v3 test platform conventions.
   - References `Moav.Provider.Abstractions`, `Moav.Contracts`, `Moav.Application`, and `Moav.Provider.SyntheticUavA`.
   - Explicitly enables `<PreserveCompilationContext>true</PreserveCompilationContext>` for runtime schema compilation.
   - Includes `Microsoft.Extensions.TimeProvider.Testing`.
   - Left `Moav.slnx` and `Directory.Packages.props` untouched per agent workflow instructions.

2. **Controlled Sources & Profiles (`ControlledSource.cs`, `SourceProfile.cs`, `Sources.cs`)**:
   - Reusable test factories for A (`demo.uav-a`), B (`demo.uav-b`), and Station (`demo.station`) fully implemented.
   - Each source maintains isolated catalogs with distinct revisions, default entities, `FakeTimeProvider` clocks, unique session IDs, bounded output channels, and health state notifications (`IProviderHealth`, `IProviderLifecycle`, `IMetadataProvider`, `IReportSource`).
   - Includes comparable count signals with unit `"count"`, along with nested fields, enums, booleans, nullable fields, and arrays.

3. **Conformance & Contract Assertions (`ProviderTests.cs`)**:
   - Runs uniform read-only contract assertions across all fakes and the real `SyntheticUavA` provider.
   - Rigorously tests metadata immutability, declared report/entity membership, schema validity against JSON Schema Draft 2020-12, payload ownership, start/cancellation/stop/disposal behavior, and health transitions.

4. **Repeatability & Sessions (`ProviderTests.cs`)**:
   - Validates that fixed seeds, start times, and manual advancement produce identical logical payloads and source timestamps.
   - Verifies session rotation on restart while excluding session randomness and receipt time from deterministic content equality.

5. **Anomaly & Timeline Controls (`ScriptTests.cs`)**:
   - Implements robust, deterministic controls for suppression, duplicate emission, delay, malformed payloads, nulls, source-time omission, pause, silence, interruption, and bounded bursts.
   - Asserts exact attempted, suppressed, emitted, duplicate, delayed, and malformed counts (`ScriptCounts`).
   - Tests multi-source independence (e.g., blocking A and interrupting B leaves station operational).

### Notes (non-blocking)
- None. Implementation is exemplary and fully adheres to all specs and architectural guidelines.
