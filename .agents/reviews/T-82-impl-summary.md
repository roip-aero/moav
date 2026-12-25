T-82 is implemented and left uncommitted. The B tests pass (58 of 58, on three runs), and so do the architecture tests (113 of 113). The test project builds in Release with 0 warnings, and `dotnet format --verify-no-changes` is clean for both projects. There was no T-82 findings file, and there was no npm work. I didn't run the full-solution checks.

| Acceptance criterion | Result |
|---|---|
| **Provider and ports** | `SyntheticUavBProvider(options?, timeProvider?)` implements all seven interfaces, with `Seed`, `IntervalMs`, `BufferCapacity` and `CatalogPath`. |
| **SIM-02: independent** | B has its own C# catalog and event generator, and uses no UAV A code or generator types. It does reuse the shared `Moav.Simulation` scheduler, anomaly pipeline and controller, which the architecture test allows. |
| **Data shape** | `unit-b` produces `b.inspection` with `summary`, `labels` and `samples[]`. `b.review-score` has unit `count`, and `summary.note` is an explicit null on every other event. |
| **PRV-01: operations** | All eight `b.sim.*` operations are declared, with the required input ranges and scenario names. |
| **Health and controls** | The pause, silent, interrupted and normal states behave as specified, and controls work while paused or interrupted. |
| **SIM-01: repeatability** | Equal seeds repeat the same events, reset raises the generation by one, and a one-slot buffer loses nothing. |
| **SIM-02: counts** | A scripted run through the scenarios matches exactly: 27 attempted, 5 suppressed, 22 emitted, 2 duplicate, 2 delayed, 2 malformed. |
| **Conformance** | `Moav.Provider.Testing` passes, including schema validation of the reports. |

**Choices I made that you might change**
- **Input names:** the operations take `count` (step and sample), `multiplier` (speed) and `scenario`. Check these match the other sources.
- **Sample:** it previews the first generated events without putting them on the stream.
- **Restart:** stop then start returns to `normal` at speed 1, and the session generation keeps rising.
- **Counts at stop:** reports still buffered or in flight stay counted as emitted.
- **Published catalog:** `synthetic/demo.uav-b/catalog.json` is a copy of the C# catalog, and a test fails if the two drift apart.

**For the orchestrator**
- Add `providers/Moav.Provider.SyntheticUavB/Moav.Provider.SyntheticUavB.csproj` and `tests/Moav.Provider.SyntheticUavB.Tests/Moav.Provider.SyntheticUavB.Tests.csproj` to `Moav.slnx`. No new packages are needed.
- Wiring B into the gateway or the combined demo isn't part of this task.
- Tests here need the `dotnet test --project <csproj>` form. My first attempt, in PowerShell, stopped at an approval prompt, and the same command ran in Bash.
