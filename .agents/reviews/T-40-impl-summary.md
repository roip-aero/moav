Implemented T-40 and recorded the [M3 feasibility evidence](docs/implementation/evidence/m3/README.md). **All verification commands passed.** Changes remain uncommitted.

### Acceptance criteria

| Criterion | Result |
|---|---|
| Seeded Release harness | Both requested modes support seed 53 and the specified arguments. |
| Correctness and saturation | Passed exact counts, integrity, ordering, source isolation, restart equivalence and disclosed overload loss. |
| Sustained workload | Completed 900 seconds with 270,000 reports committed, 6,750,000 present observations, 2,250,000 absences and zero drops. |
| SQLite feasibility | All latency and storage targets passed. Before-and-after measurements retained. |
| Reproducibility | Recorded commands, configuration, machine details, percentile method, raw measurements and limitations. Updated native history documentation. |
| Exit verification | Updated [roadmap](docs/implementation/roadmap.md) and [requirements](docs/implementation/requirements.md), including partial evidence and remaining M4–M9 obligations. |
| Project ownership | `Moav.slnx` and `Directory.Packages.props` untouched. |
| H1 finding | Feasibility measurements and verification evidence supplied. |

### Measured results

| Measurement | Actual | Target |
|---|---:|---:|
| Commit p95 | 640.94 ms | <2,000 ms |
| Current lookup p95 | 0.144 ms | <100 ms |
| Raw read p95 | 82.28 ms | <500 ms |
| Parent lookup p95 | 1.97 ms | <200 ms |
| Projected one-hour database | 5.08 GiB | ≤10 GiB |

**Limitation:** The passing run used 2,048 recorder slots. An earlier run at the gateway default of 1,024 lost 136 reports. The default remains unqualified at this workload.

### Verification

- Release builds and formatting passed.
- .NET — 1,052 passed, including 78 provider conformance tests, zero skipped.
- Vitest — 585 passed, zero skipped.
- npm lint, formatting, build and full `scripts/verify.ps1` passed.

**Orchestrator integration:** Add `scripts/history-load/Moav.HistoryLoad.csproj` to the solution. No additional NuGet packages are needed.