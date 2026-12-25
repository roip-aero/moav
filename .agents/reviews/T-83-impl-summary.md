T-83 is done: both providers and their tests are written, and every listed verify command passes. There was no findings file for T-83, so there were no earlier blockers to fix. Nothing is committed.

**Results (Release)**

| Check | Result |
| --- | --- |
| Build, both providers | 0 warnings, 0 errors |
| GroundStation tests | 61/61 passed |
| Benchmark tests | 18/18 passed |
| Architecture tests | 113/113 passed |
| `dotnet format --verify-no-changes`, all four new projects | clean |
| `npm run format:check` | clean |

I ran both new test suites three more times with no failures.

**Acceptance criteria**

- **Station ports and report:** `GroundStationProvider` implements the same seven ports as the UAV sources. It reports `station.activity` for `desk-1` under `demo.station`, and `station.depth` at `/queueDepth` has unit `count`. Its activity is its own repeating script and references neither UAV.
- **PRV-01:** all eight `station.sim.*` operations are declared, with the required ranges and 11 scenarios.
- **SIM-01:** paused, silent and interrupted are distinct states, controls run while paused, and reset raises the session generation.
- **Benchmark shape:** `demo.benchmark` is read-only, with 100 reports, 5,000 signals and two schemas, loaded from `synthetic/benchmark/definition.json`.
- **Rates:** one simulated second gives 300 reports, 7,500 present values and 2,500 absent fields. The peak option gives 1,500 reports/s for 10 s, then returns to 300.
- **Backpressure:** statistics give offered, emitted and delayed counts. With a 10-report buffer and no reader, one second shows 300 offered, 0 emitted and 290 delayed.
- **Conformance:** both providers pass `Moav.Provider.Testing`. No performance was measured or claimed.

**Choices to check**

- **Station has no seed option,** because a script needs none. The later composition task asks for per-source seeds, so it may expect one.
- **`openViews` is optional in the station's schema,** so the `suppress-field` scenario has a field it can remove.
- **Benchmark counts:** "emitted" means handed to the reader, not just buffered. "Delayed" means a due report that had to wait because the buffer was full.
- **Definition validation:** the provider checks the definition in C# when it loads it; only the tests check it against the JSON schema.
- **Duplicated code:** the station's lifecycle and health code largely copies UAV B's, since sharing it meant editing files outside this task.

**For the orchestrator**

- **Add to `Moav.slnx`:**
  - `providers/Moav.Provider.GroundStation`
  - `providers/Moav.Provider.Benchmark`
  - `tests/Moav.Provider.GroundStation.Tests`
  - `tests/Moav.Provider.Benchmark.Tests`
- **Packages:** nothing new. The tests use `Corvus.Json.Validator` and `Microsoft.Extensions.TimeProvider.Testing`, both already declared centrally.

**Files added** (all new, within the owned paths)

- `providers/Moav.Provider.GroundStation/`
- `providers/Moav.Provider.Benchmark/`
- `tests/Moav.Provider.GroundStation.Tests/`
- `tests/Moav.Provider.Benchmark.Tests/`
- `synthetic/demo.station/`: catalog, script, script schema, README
- `synthetic/benchmark/`: definition, definition schema, README

I wrote the tests before the providers but did not run them first to see them fail. Access to the main checkout's `.agents/GOAL.md` was blocked, so I read the worktree copy, which covers only M0 and M1.
