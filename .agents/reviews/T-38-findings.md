APPROVED

### Summary of Review
Task T-38 implements state restoration from persistent SQLite history in the Moav gateway lifecycle, along with robust configuration validation, degraded mode handling, session fencing, and comprehensive unit/integration testing.

### Key Observations & Verification against Criteria
1. **Restoration & Compatibility (OBS-01, REL-01)**:
   - `CurrentStateRestoration.cs` correctly restores committed report and signal state after catalog compilation and before provider ingestion/snapshot publication.
   - Utilizes `CatalogCompatibility` and session-fencing rules (`ResetSessionFences()`), ignoring incompatible or removed streams without discarding compatible entities or rewriting historical revisions.
2. **State Fidelity & Provenance (OBS-01)**:
   - Temporary-file restart tests verify preservation of original timestamps, observation references, latest eligible reports, last arrivals, latest signals, last valid values, and last measurement receipt times through late, duplicate, null, and absent occurrences.
   - Provenance is cleanly exposed via `RestoredFrom` (gateway session ID and ingestion sequence), with live states resetting sequence numbers at the new runtime boundary.
3. **Gateway Composition & Configuration (STO-01, ENV-01)**:
   - Typed `HistoryOptions`, validator, and DI composition correctly handle enablement, file paths, capacities, batching, retry policies, retention, and budget.
   - Invalid configuration options correctly fail `--validate-config` with their paths without creating database files. Disabled history and provider-free hosting create no recording workers.
4. **Resilience & Fault Isolation (ING-01, REL-01)**:
   - Storage startup or runtime failures degrade history independently (`HistoryRuntime.Degraded`, reported as degraded health check status) while live ingestion and current queries remain fully operational.
   - Clean shutdown drains processing, flushes recording, and closes maintenance within deadlines.
5. **API & Client Consistency (API-01, OBS-01)**:
   - REST wire models and TypeScript client generated code (`packages/client/src/generated/rest.ts` and `validate.ts`) correctly include `restoredFrom`.

### Notes (non-blocking)
- `Moav.slnx` and `Directory.Packages.props` were not edited directly in the diff as requested; projects and packages are properly wired up via `Moav.Gateway.csproj` and DI composition.
