Implemented T-28 with 13 new integration cases covering origin isolation, anomaly classification, session fencing, backpressure, snapshot sequencing, and overflow accounting.

**Files added**
- `tests/Moav.Provider.Conformance.Tests/Integration/IngestionTests.cs`
- `tests/Moav.Provider.Conformance.Tests/Integration/Pipeline.cs`

**Verification**
- Release build passed with zero warnings or errors.
- All 64 conformance tests passed.
- Formatting verification passed.

No new projects or packages are required. Production code, SDKs, wire contracts, and storage remain unchanged. Changes are uncommitted.