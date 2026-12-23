Implemented T-25. All seven changed files are under `tests/Moav.Provider.Conformance.Tests/`. No commits were made.

### Acceptance criteria

| Criterion | Result |
|---|---|
| PRV-01 / CAT-01 | Added the net10.0 xUnit v3 project with the required references, compilation context and testing package. |
| Three controlled sources | Implemented independent A, B and station factories with distinct catalogs, entities, clocks, sessions, bounded queues, health and comparable count signals. |
| Read-only conformance | Shared assertions cover all three fakes and SyntheticUavA, including metadata, schema validation, ownership, cancellation, lifecycle and health. |
| SIM-01 | Verified deterministic replay and distinct restart sessions. |
| OBS-02 / SIM-02 | Implemented all requested anomaly controls and verified exact scripted counts of 14 attempted, 4 suppressed, 11 emitted, 1 duplicate, 1 delayed and 1 malformed. |
| Synchronization and scope | Used FakeTimeProvider and explicit synchronization. Fixed pre-start reader cancellation. No production providers, gateway configuration or public ports added. |

### Verification

- Release builds passed with zero warnings and errors.
- Conformance tests passed **28/28**.
- Existing SyntheticUavA tests passed **56/56**.
- Formatting verification passed for all three projects.
- `git diff --check` passed.
- npm checks were inapplicable because no npm files changed.

**Orchestrator follow-up:** Add `tests/Moav.Provider.Conformance.Tests/Moav.Provider.Conformance.Tests.csproj` to `Moav.slnx`. No new central package declarations are needed. Both shared files remain untouched.