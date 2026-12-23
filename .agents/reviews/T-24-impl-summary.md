Implemented T-24 on `agent/T-24-m2-quality-state`. Changes remain uncommitted in the working tree.

### Acceptance criteria

| Criterion | Result |
|---|---|
| Shared quality timeline | Fixed UTC JSON fixture replayed with `FakeTimeProvider`, checking state after every step. |
| Freshness and availability | Covers never received, unknown, threshold boundary, stale, explicit null and absence. |
| Timestamp ordering | Verifies timestamp precedence, receipt fallback, equal-time ordering, independent report and signal updates, and late-arrival diagnostics. |
| Observation identity | Covers every identity component, missing and empty IDs, distinct references, semantic JSON comparison, conflicts and FIFO eviction. |
| Synthetic sessions | Explicit origin-scoped generation markers permit rewinds and fence retired sessions with bounded state. The simulation controller must supply these markers. |
| Validation and diagnostics | Verifies atomic rejection, expected-range flags, bounded diagnostics and observable evictions. |
| Existing invariants | Preserves ordered processing, gateway-owned fields, snapshot boundaries and delivery modes. Durable restoration remains deferred to M3. |

### Verification

- Release builds passed for all four affected projects with zero warnings and errors.
- Domain tests passed **33/33**.
- Application tests passed **232/232**.
- `dotnet format --verify-no-changes` passed for all four projects.
- `git diff --check` passed.

Nine files changed across domain state, application ingestion and live state, tests and the shared quality fixture. No npm work was required.

**No new projects or packages are needed.** `Moav.slnx` and `Directory.Packages.props` remain untouched.