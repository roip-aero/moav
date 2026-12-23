Implemented T-27 in the working tree, without committing.

- Added `Moav.Provider.Demo` with fixed three-role composition, immutable catalog validation, bounded FIFO queues, fair arbitration and independent source health.
- Added 23 composition tests covering collisions, backpressure, cancellation, recovery and failure isolation.
- Updated the conformance test project reference.

**Verification:** Both Release builds passed with zero warnings. All 51 conformance tests passed. Both format checks passed. No npm files changed.

**Orchestrator follow-up:** Add `providers/Moav.Provider.Demo/Moav.Provider.Demo.csproj` to `Moav.slnx`. No new NuGet packages are required.

Gateway configuration and real source selection remain deferred to M7.