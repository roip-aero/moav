# T-107 notes (orchestrator)

State at handoff: M9 gate findings C1, H1 (T-110), M1, M2, M3, L1, L2, L3 (T-111), H2 (T-113), M4 (T-112) are merged.
T-107 covers the rest: H3 and L4 plus the doc criteria, with H2 and M4 evidence reported in the docs.

Orchestrator load runs on a quiet machine, worktree C:/Workspaces/wt-perf at e692ed5 (after T-112), outputs:
- C:/Workspaces/wt-perf/artifacts/load/benchmark-final.json        (log C:/Workspaces/perf-benchmark.log)
- C:/Workspaces/wt-perf/artifacts/load/endurance-15m-final.json    (log C:/Workspaces/perf-endurance-15m.log)
- C:/Workspaces/wt-perf/artifacts/load/endurance-2h.json           (`--duration 02:00:00 --retention-minutes 60`, log C:/Workspaces/perf-endurance-2h.log)
- C:/Workspaces/wt-perf/artifacts/load/endurance-8h-release.json   (`--duration 08:00:00 --release`, log C:/Workspaces/perf-endurance-8h.log)
Copy them into docs/implementation/evidence/m9/performance/ (replace superseded files, keep the history table of
earlier attempts) and report every target from these numbers. Do not rerun them.

Coverage after T-112: core 92.89% (target 90), C# SDK 87.93% (target 85); scripts/coverage-gates.json has no
shortfalls. Rerun `node scripts/coverage.mjs` for the final numbers.

Known limit to record (from T-113): the fast aggregate path covers received-time queries without a previous value,
2 to 256 signals. Effective-time and source-time aggregate queries over a full hour were not measured and may be slow.

Container checks (T-103 deferred verify: `node scripts/compose-smoke.mjs` and the deploy Playwright config) need
Docker Desktop, which is not running. Unless the orchestrator says otherwise, mark them not run.

## Update after T-113 to T-117

- The perf worktree now runs current main. Final evidence files: benchmark-final.json, endurance-15m-final.json,
  endurance-2h.json and endurance-8h-release.json (all at eef9c5b, before T-115), plus
  C:/Workspaces/wt-perf/artifacts/load/endurance-2h-after-t115.json (log C:/Workspaces/perf-endurance-2h-after-t115.log),
  the confirmation after T-115.
- 8-hour release run at eef9c5b: FAILED only on "20 series over one hour" (p95 2.0 to 2.4 s in 84 of 96 windows);
  every other target passed in every window, no unexplained loss, memory 455 to 545 MiB flat, database 5.2 GiB flat.
  Report it exactly so: it was not repeated after T-115.
- T-115: 5-minute run on a 60-minute prefilled database (`--prefill-minutes 60`): series p95 3,487 -> 532 ms (max 2,010);
  the prefill exposed 1,370 lost reports after a restart (retention purge holding the writer), fixed. Limits to record:
  the speed comes from an in-memory cache, so the first query for a selection (or after a restart) is still about 2 s;
  gateway startup on a 5 GiB database takes about 3 minutes (rebuilds current state from retained history).
- T-114 fixed unnamed comboboxes; the Compose smoke and the Compose-served Playwright suite (6/6) passed with Docker
  Desktop running: record them as run and passed (T-103 deferred verify done).
- T-116 refreshes the demo screenshots in docs/implementation/m8-screenshots/.
