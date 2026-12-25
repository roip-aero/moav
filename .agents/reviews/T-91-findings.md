APPROVED

### Summary of Review

Task T-91 has been successfully implemented across all specified acceptance criteria and workflows:

- **DEMO-01 / Simulation Acceptance Walkthrough (`scripts/m8-walkthrough.mjs` & `scripts/m8-processes.mjs`):** Starts a gateway with `Provider:Type=Demo`, uses `@moav/client` exclusively to discover origins (`demo.uav-a`, `demo.uav-b`, `demo.station`), subscribes comparable `count` signals and reports, and resolves parent observation references correctly.
- **Source Interruption & Recovery:** Validates that interrupting source B degrades health while A and station continue updating, and that restoring B reconciles snapshot and history without duplicate current updates. Station scenarios leave UAV scenarios and counters on the normal path.
- **BFF-01 & Standalone Restarts:** Runs the reference BFF against the combined gateway with two downstream consumers (workflow 7), tests cancellation isolation, and restarts in standalone `SyntheticUavA`, `SyntheticUavB`, and `GroundStation` modes (workflow 6).
- **APP-02 / Operation Outcomes (`tests/Moav.Gateway.Tests/Demo/OperationOutcomeTests.cs`):** Comprehensive unit test coverage proving success, input schema validation rejection, cancellation, timeout (`timeoutMs`), and invalid output handling.
- **OBS-02 / Anomaly & Current State (`tests/Moav.Gateway.Tests/Demo/AnomalyCurrentStateTests.cs`):** Parametrized test covering duplicate, late, malformed, and no-source-time scenarios across all three sources, asserting exact observation flags, rejection diagnostics, and unchanged current state.
- **SUB-01 / Slow Consumer (`tests/Moav.Gateway.Tests/Demo/SlowConsumerTests.cs`):** Stalled consumer burst test verifying `DeliveryGap` (`queueOverflow`) for the stalled consumer only while the fast consumer receives all observations.
- **Backend Fix & Test (`tests/Moav.Gateway.Tests/Requests/Hosting/LockedLedgerTests.cs`):** Fixed SQLite lock release timeout test reliability using dedicated long-running threads (`OnOwnThread`).
- **Safety & Compliance:** Process cleanup and watchdog timers implemented in `m8-walkthrough.mjs`, JSON output support (`--output`), non-zero exit on failure, no edits to `Moav.slnx` or `Directory.Packages.props`, and no OpenAPI drift.
