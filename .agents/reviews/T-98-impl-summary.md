All T-98 findings are addressed and the verify commands pass. Nothing is committed.

**The failing test:** the test was right and the change was wrong. My earlier change kept only the newest pending health state for UAV A. A fault is recorded first and published later, so an immediate restart overwrote `generator-fault` before subscribers saw it. UAV A now keeps a queue of up to 8 pending states, dropping the oldest and counting it when full. The test is unchanged and passes.

**1. Every finding fixed, each with a regression test**

| Finding | Fix |
|---|---|
| H2: late scenario holds every report | UAV A's delay window now follows the configured interval. A 5,000 ms test checks delivery order and classification. |
| H3: resume drops accepted steps | Accepted steps are delivered before timed production resumes, including when the reader is blocked. |
| H4: unwritten reports counted as emitted | Only reports that reach the buffer count as emitted; the rest count as suppressed on stop. Tested on UAV A, UAV B and the ground station. |
| M1: no event on scenario change | The health reason code now includes the scenario, for example `paused-malformed`. |
| M2: no replay record | A new `ReplayJournal` records versions, seed, start time, period and ordered inputs. Replay tests cover UAV A, UAV B and the ground station. |
| M3: unbounded health queues | UAV B, ground station and benchmark keep only the newest pending state; UAV A keeps up to 8. All count what they drop. |
| L1: origin ignored on delayed release | The origin is now part of the matching key. |

This round I added the missing tests for M1, M2 and M3 in three new files. I did not run the regression tests against the old code, so "fails before the fix" rests on reading it.

**2. No regression**
- **Verify commands:** the build has 0 warnings, and all five test projects passed three times (Simulation 90, UAV A 118, UAV B 64, ground station 67, benchmark 19).
- **Full solution:** one run of `dotnet test --solution Moav.slnx` had 2,238 passed, 0 failed and 4 skipped.
- **Format:** `dotnet format --verify-no-changes` is clean on the simulation, UAV A, UAV B, ground station and benchmark projects and their tests. There was no npm work.

**3. `Moav.slnx` and `Directory.Packages.props`:** neither was edited.

**Limits to check before merging**
- **M2 is only partly covered:** replay records live in memory (last 16 sessions, 1,024 inputs each) and are lost on process restart. The finding's example of investigating after a restart or deployment still fails. Persisting or exposing the records needs gateway work outside this task's files.
- **Diagnostics not surfaced:** `ReplaySessions` and `SkippedHealthTransitions` are provider properties; I added nothing outside the providers to publish them.
- **Behaviour changes:**
  - The simulation engine version is now `2`.
  - A scenario's timeline now starts from the last sampled event when replay is recorded.
  - Simulation-mode health reason codes are now names like `active-normal` or `producing-normal` instead of `started`.
