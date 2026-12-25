### H2. UAV A’s late scenario can suppress every report indefinitely

**Location:** `providers/Moav.Provider.SyntheticUavA/SimulationCore.cs:32–35`, `synthetic/demo.uav-a/dataset.json:51`, `providers/Moav.Simulation/Anomalies/AnomalyPipeline.cs:254–276`

The interval override changes the scheduler period while retaining the dataset’s fixed anomaly timeline.

**Failure scenario:** Configure the valid `IntervalMs=5000` and activate `late`. Every event occurs at the same point in the repeating 5,000 ms delay window. Every report is held, and the release logic is never reached because it requires a subsequent non-delayed report. After 64 held reports, subsequent reports are suppressed.

The source remains active while the gateway receives no reports. SIM-02 requires a preserved late occurrence without current-state rollback.

**Minimal fix:** Derive the late timeline from the effective report period, as B and the station do, or express this scenario in event counts. Test the 5,000 ms override and verify both delivery order and gateway classification.

### H3. Resume silently discards successfully accepted manual steps

**Location:** `providers/Moav.Simulation/Scheduling/SimulationScheduler.cs:145,173`, `providers/Moav.Simulation/Control/SimulationController.cs:121`

`Step` acknowledges queued events, but `Resume` clears the pending count regardless of how many events the producer has consumed.

**Failure scenario:** Pause a source, successfully request three steps, then resume before the producer runs. With a frozen fake clock, no stepped event is delivered. With a full report channel, the number delivered depends on when the reader frees capacity.

Identical ordered control inputs can therefore produce different logical sequences, violating SIM-01 repeatability.

**Minimal fix:** Preserve and drain accepted steps before resuming timed production. Add a deterministic test that calls step and resume consecutively without advancing the clock, including a backpressured producer.

### H4. Synthetic diagnostics count reports that never enter the report stream

**Location:** `providers/Moav.Simulation/Anomalies/AnomalyPipeline.cs:284–292`, `providers/Moav.Provider.SyntheticUavB/SyntheticUavBProvider.cs:380–390`, `providers/Moav.Provider.GroundStation/GroundStationProvider.cs:379`, `providers/Moav.Provider.SyntheticUavA/SimulationSession.cs:87–108`

The anomaly pipeline increments emitted counts for the entire generated batch before the provider writes that batch to its bounded channel. Cancellation abandons outstanding writes without correcting the counters.

**Failure scenario:** Use a capacity-one buffer, activate a five-report burst and leave the reader blocked. Stop the provider after the first write. Statistics report five emitted occurrences, although four never entered the buffer and cannot be drained. Duplicate and malformed totals can similarly overstate delivered occurrences.

This undermines the SIM-02 requirement to compare production counts with observed anomalies.

**Minimal fix:** Account for successful channel admissions separately from generated emissions. On shutdown, classify unwritten occurrences as suppressed or explicitly abandoned. Test a partially written burst and compare final counters with drained reports.

### M1. Active-to-active scenario changes produce no health activity event

**Location:** `providers/Moav.Provider.SyntheticUavA/SyntheticUavAProvider.cs:408`, `providers/Moav.Provider.SyntheticUavB/SyntheticUavBProvider.cs:532`, `providers/Moav.Provider.GroundStation/GroundStationProvider.cs:526`

Providers publish a transition only when connectivity or activity changes. The active scenarios share the same connectivity, activity and generic reason.

**Failure scenario:** One client changes B from normal to duplicate, then to malformed. Another health subscriber receives neither transition because B remains connected and active. Scenario changes while paused have the same problem.

This leaves the activity-event portion of OPS-03 and `simulation.md:30` unmet.

**Minimal fix:** Expose the current scenario through stable health metadata or a scenario-specific reason code. Update `ChangedAt` and publish when that value changes. Verify visibility from a second client.

### M2. Required simulation replay metadata is not recorded

**Location:** `providers/Moav.Simulation/Scheduling/SimulationScheduler.cs:3–8`, `providers/Moav.Provider.SyntheticUavA/SimulationCore.cs:28–35`, `providers/Moav.Provider.SyntheticUavB/InspectionRun.cs:46–54`

The engine version is defined, and the providers retain enough internal state to generate reports, but there is no complete replay record tying a session to its engine version, dataset revision, scenario revision, seed, start time and ordered inputs.

**Failure scenario:** After a restart or deployment change, an investigator has historical anomalous reports and request history but cannot reconstruct the exact engine and scenario configuration that generated them. Equal-seed unit tests cannot establish reproducibility of that recorded run.

`simulation.md#repeatability` explicitly requires these inputs to be recorded.

**Minimal fix:** Capture versioned session metadata at startup and reset, and associate applied controls with their logical position and order. Add a replay test reconstructed from the recorded information.

### M3. Provider health notification queues are unbounded

**Location:** `providers/Moav.Provider.SyntheticUavB/SyntheticUavBProvider.cs:40,542–566`, `providers/Moav.Provider.GroundStation/GroundStationProvider.cs:39,536–560`, `providers/Moav.Provider.Benchmark/BenchmarkProvider.cs:33,407–431`

The providers enqueue each health transition in an unbounded `Queue<ProviderHealthSnapshot>`. A single publisher drains it outside the state lock. Concurrent publishers return while that publisher is active.

**Failure scenario:** A health subscriber blocks during delivery. Concurrent pause/resume commands continue to enqueue snapshots indefinitely. The bounded gateway subscription queue offers no protection against this upstream accumulation.

This conflicts with the bounded-resource and visible-loss requirements of ADR-005.

**Minimal fix:** Bound the pending health snapshots, preferably by coalescing to the newest complete state, and expose any skipped transitions. Exercise a blocked handler with sustained concurrent controls.

### L1. Delayed anomaly release does not include the origin in its matching key

**Location:** `providers/Moav.Simulation/Anomalies/AnomalyPipeline.cs:270–281`

Held observations are released by matching entity and report IDs alone.

**Failure scenario:** A shared pipeline receives a delayed observation from one origin and a newer observation from another origin using the same local entity and report identifiers. The second origin incorrectly advances the first origin’s delay counter and releases its observation.

The current combined composition uses separate pipelines, limiting the immediate impact. The reusable simulation library nevertheless allows origin selection and should preserve origin isolation.

**Minimal fix:** Include `ProviderId` in the held-observation comparison and add a two-origin test with identical local identifiers.

---

**CI coverage:** The new simulation, UAV B, ground-station and benchmark test projects are included in `Moav.slnx:30–33`. Both `scripts/verify.sh:16` and `scripts/verify.ps1:15` run the full solution, so the existing Linux and Windows verification jobs include them. The missing walkthrough and gateway anomaly assertions remain outside that coverage.

**Review limitation:** Static review only. I did not execute builds or tests, preserving the requested read-only scope. No files were edited.

