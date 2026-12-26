The M9 documentation is written and every listed verify command passes, but **one step is left for you: the five load-result JSON files aren't copied yet**. Reading outside this worktree worked, but copying needed an approval nobody could give. The new docs link to those files, so run this before committing:

```powershell
Copy-Item C:\Workspaces\wt-perf\artifacts\load\benchmark-final.json, C:\Workspaces\wt-perf\artifacts\load\endurance-15m-final.json, C:\Workspaces\wt-perf\artifacts\load\endurance-2h.json, C:\Workspaces\wt-perf\artifacts\load\endurance-2h-after-t115.json, C:\Workspaces\wt-perf\artifacts\load\endurance-8h-release.json C:\Workspaces\wt-T-107\docs\implementation\evidence\m9\performance\
```

**M9 is not fully met, and the documents say so.**

**Differences from the handoff notes**
- The two-hour run before T-115 also missed the 20-series query target, in 12 of its 24 windows.
- Memory in the eight-hour run ranged from 395 to 579 MiB, not 455 to 545.
- `GET /catalog/revisions/{revision}` and response compression are in `api.md` but not implemented.

**Verify results**

| Check | Result |
| --- | --- |
| .NET build and format | 0 warnings, clean |
| .NET tests, solution run | 2,700 passed, 0 failed, 4 skipped |
| `npm test`, three runs | 981 Vitest passed, 1 skipped; 2 root Node tests passed |
| Lint, format check, npm build | Pass |
| Branch coverage | Domain 92.72%, C# SDK 88.10%, TypeScript SDK 86.63%, application 87.78%; all meet target |
| `compose-check.mjs` | Pass |

**By acceptance criterion**
- **Roadmap exit notes:** added, covering what passed, failed, wasn't run and remains before V1.
- **Requirements status:**
  - `TEL-01`, `ARC-01` and `HIS-02` are now passed locally.
  - `SYS-01`, `DEP-01`, `ENV-01`, `TST-01`, `TST-02`, `CI-01`, `REL-01`, `API-01`, `REC-01`, `BFF-01` and `DOC-01` stay Partial, each with its reason.
  - Other rows that mention M9 are updated too.
- **Test count table:** three consecutive per-project runs gave identical counts with no failures. Earlier tables are unchanged.
- **Seven workflows and `ARC-01`:** mapped to named tests; the demo browser suite passed 32 of 32. A saturated consumer on a BFF connected to a real gateway is marked open.
- **`development.md`:** startup modes, volumes, origin allowlist, telemetry, coverage, load and endurance are documented, with a run or not-run table.
- **Gate findings:**
  - **H2 (latency):** the series query passes after T-115, but the first, uncached query still takes about 2 s.
  - **H3 (endurance):** both runs happened; the eight-hour one **failed** and wasn't repeated after the fix.
  - **M4 (coverage):** closed.
  - **L4 (specification):** `verification.md` now links to the measurements.

**Not run here**
- `verify-clean.mjs`, Docker and Compose, `m8-walkthrough.mjs` and `compose-smoke.mjs --self-test` needed approval or were left out because Docker did.
- Aspire `dotnet run`, Linux, Node 20 and the CI results were not checked either.
- The Compose smoke and served-demo suite results come from your notes. They predate T-115 and T-116, so they're worth rerunning before release.

**Still open:** the T-116 summary reports two unnamed Gateway test failures in one solution run. They didn't recur here, and the exit record lists them as open.

**Files changed:** `README.md`, `docs/development.md`, `docs/specification/verification.md`, and under `docs/implementation/`: `roadmap.md`, `requirements.md`, `evidence/m9/README.md` (new) and `evidence/m9/performance/README.md`. I kept the older result files as history. No projects or packages need adding, and nothing is committed.
