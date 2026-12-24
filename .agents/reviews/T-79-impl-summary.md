T-79 is implemented and left uncommitted in the worktree. All the task's verify commands pass:

| Check | Result |
| --- | --- |
| `dotnet build` of `Moav.Simulation` (Release) | 0 warnings, 0 errors |
| `Moav.Simulation.Tests` | 86 passed, 0 failed |
| `Moav.Architecture.Tests` | 113 passed, 0 failed |
| `dotnet format --verify-no-changes`, both projects | clean |
| `npm run format:check` | clean |

There was no `T-79-findings.md`, so there were no review blockers. I couldn't read `.agents/GOAL.md` (access was blocked), so I worked from the architecture context, `M7-tasks.json` and `simulation.md`. I wrote the tests alongside the code, not strictly before it.

**Orchestrator: add to `Moav.slnx`**
- `providers/Moav.Simulation`
- `tests/Moav.Simulation.Tests`

No new package versions are needed. The tests use the already central `Corvus.Json.Validator` and `Microsoft.Extensions.TimeProvider.Testing`.

**Acceptance criteria**
1. **Structure:** `Moav.Simulation` has no project or package references, and all public types are in the four namespaces (both tested). `Anomalies`, `Control` and `Scheduling` don't use `Generators`, so UAV B can use them.
2. **Generator types:** the 12 listed types plus `null` are registered. An unknown type, unknown member or bad bound fails with its JSON path, and strings such as `"${1+1}"` stay literal.
3. **Determinism:** each generator's stream comes from the seed and `providerId/entityId/reportId/generatorId`. Tests cover equal replay, and adding or reordering generators and reports.
4. **Schema:** it is in `synthetic/schemas/dataset.schema.json`. The loader and schema both accept the valid document and both reject 22 invalid ones. The loader alone enforces rules the schema can't express, such as `min <= max`, unique IDs, existing targets and behaviour order.
5. **Scheduling:** real, accelerated (0.1–100) and manual modes give the same event sequence under `FakeTimeProvider`.
6. **Controls:** pause, resume, step, reset, speed and scenario selection work as specified, including while paused.
7. **Anomalies:** all 11 behaviours are covered with exact fixed-seed counts, including timelines, limits, stop and activation.
8. **Delay buffer:** it holds 64 occurrences by default. Overflow is counted as suppressed and also as `Overflowed`.
9. **UAV B independence:** the architecture test rejects a reference to UAV A or use of the generators, and passes while B's folder is absent.

**Choices the wave 2 tasks need to know**
- **Generator IDs:** every generator needs an explicit `id`, unique within its report.
- **Behaviour order:** scenario behaviours must be listed in the fixed application order, or loading fails.
- **Counting:** repeat and burst add to `attempted`, so `attempted = emitted + suppressed + pending` always holds. Removed fields are counted separately in `SuppressedFields`.
- **`interrupted` scenario:** it isn't an anomaly behaviour, so each provider has to stop producing for it.
- **Correlated values and cycling fields:** the generators don't link fields. UAV A's "x is null while unavailable" and Benchmark's rotating optional signals need provider code.
