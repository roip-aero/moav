# M0 + M1 vertical slice: final report (2026-12-22)

## Result

All 11 tasks are merged into `main`. Final verification on `main` (commit after "Merge T-11"):

| Check | Result |
|---|---|
| `scripts/verify.ps1` | exit 0 |
| .NET Release build | 0 warnings, 0 errors |
| .NET tests (`dotnet test --solution Moav.slnx`) | 676 passed, 0 failed |
| `@moav/client` (TypeScript SDK) Vitest | 382 passed |
| `@moav/demo` (Vue) Vitest | 58 passed |
| Playwright e2e against the real gateway | 2 passed (run twice) |
| `scripts/smoke.ps1` | exit 0: the same observation reaches the C# and TS SDKs with matching providerId, entityId, signalId, timestamps, sequence and value; trace id logged for a REST request; clean shutdown |

## Goal and ADRs

- **M0** (foundation, hosting, telemetry, dependency-direction checks): T-01, T-02 and T-04. The architecture tests enforce the dependency directions from the ADRs.
- **M1** (first working vertical slice): synthetic provider A → ingestion core → gateway REST + SignalR → C# SDK and TypeScript SDK → Vue reference app. This is covered by T-03 and T-05 to T-11, plus the cross-SDK smoke test.
- One binding decision was deferred and recorded in `.agents/context/architecture.md`: OpenAPI-generated TypeScript REST types. M1 uses hand-written types with runtime validation.

## Tasks by agent

The implementer and reviewer were always different models. The Gemini advisory reviews (from 2026-12-21) never decided a verdict.

| Task | Implementation | Review gate | Fix rounds |
|---|---|---|---|
| T-01 Foundation and toolchain | Claude | Codex | 1 |
| T-02 Hosting, probes, telemetry, AppHost | Claude | Gemini | 0 |
| T-03 Contracts, provider ports, fixture | Claude | Codex | 3 |
| T-04 Dependency-direction checks | Claude | Gemini | 0 |
| T-05 Synthetic provider A | Claude | Codex | 6 (user-approved) |
| T-06 Ingestion core | Claude, then Codex for later rounds | Codex | 4 + extra |
| T-07 Gateway REST + SignalR | Claude, then Codex for later rounds | Codex | 4 + extra |
| T-08 C# SDK | Claude (rounds 1-3), Codex (gateway integration, rounds 4-5) | Codex | 4 + targeted |
| T-09 TypeScript SDK | Claude, then Codex (rounds 6-7) | Codex | 4 + extra + targeted |
| T-10 Vue reference app | Claude, then Codex (final fixes) | Codex | 4 + targeted |
| T-11 Integration, smoke, docs | Codex | Gemini (independent smoke run by the orchestrator) | 0 |

**Retry-cap policy (user decision):** one extra round after the cap, then merge unless a crash or data-correctness bug remains. T-08, T-09 and T-10 each had such findings after the extra round; Codex fixed them with targeted regression tests, and they merged without another full review.

## Agent limitations encountered

- **Gemini:** the default model returned 503. The free tier (`gemini-3.5-flash-lite`) caps input at 250k tokens/min, so it could not implement, and it failed on diffs of ~5k+ lines. It approved T-06, T-07 and T-10 where Codex found real blockers, so treat its approvals as weak.
- **Codex:** hit its usage limit twice. The 2026-12-22 wait was extended about 6.5 h because the scheduled resume job paused while the PC slept.
- **Claude:** hit the 5-hour limit twice; subagents were resumed afterwards.

## Follow-ups

Recorded per task in `.agents/TASKS.json` (`follow_ups`).

- **T-05 provider:** a first-timer failure can let StartAsync report success while already faulted; two TimerPrecisionTests synchronization races; non-system clocks re-check about every 1 ms.
- **T-06 ingestion:**
  - Exponential expansion on acyclic schema chains.
  - SchemaPathChecker ignores const and enum-as-type constraints, and checks enums per anyOf branch.
  - Missing queue metrics.
- **T-07 gateway:**
  - A Faulted provider still accepts subscriptions.
  - Shutdown init is not linked or awaited.
  - Provider stop is not bounded by the 15 s deadline.
  - Missing descriptor `search` parameter.
  - HubException logged at Error.
  - Double StopAsync throws ObjectDisposedException.
- **T-08 / T-09 SDKs:** both diffs (6k and 9k lines) kept surfacing narrower races. Run one more full review of `src/Moav.Client` and `packages/client` after M1.
- **T-09:** OpenAPI-generated TS REST types (deferred).
- **T-10:**
  - eslint-plugin-vue: `.vue` files are not linted.
  - The SDK has no connection-state event (the demo polls every 500 ms).
  - A real `Provider:CatalogPath` override would replace the Playwright route interception.
- **T-11 / environment:**
  - Node 20 and non-Windows runs are untested.
  - The Aspire demo uses `AddExecutable`; migrate to a JS/Vite hosting integration.
  - npm warns that eslint 9.39 is deprecated.
- **Repo hygiene:**
  - `Moav.slnx` is owned by no task; the orchestrator added the Client projects.
  - The stale branches `agent/T-01-foundation`, `agent/T-02-hosting` and `agent/T-03-contracts` are not ancestors of `main`.
  - The folder `C:\Workspaces\wt-T-11` (ignored build output only, no longer a worktree) was locked and needs manual deletion.

## Addendum (2026-12-23): SDK hardening

Full-source Codex reviews of both SDKs (`.agents/reviews/SDK-*-full-review.md`) found 33 findings. Per the user's decision, the Critical and High ones (C#: 1 + 7, TypeScript: 2 + 5) were fixed in T-12 and T-13. Codex implemented both; Claude (Sonnet) subagents reviewed them, and one C# blocker (wire ID length) was fixed and re-approved. Both SDKs now use a random nonce wire subscription ID per subscribe attempt, mapped to the user-facing ID, which removes the reconnect/ID-reuse race class.

Verification on `main` after both merges: `scripts/verify.ps1` exit 0. Results: 708 .NET tests, 0 warnings; 397 `@moav/client` and 58 `@moav/demo` tests; Playwright 2/2; smoke test matched. The medium and low findings and the public API changes are recorded as follow-ups on T-12 and T-13.

## Addendum 2 (2026-12-23): SDK medium and low findings

The remaining 18 findings from the full SDK reviews (7 Medium and 2 Low per SDK) were fixed in T-14 (C#) and T-15 (TypeScript). Codex implemented both, each fix with a regression test; Claude (Sonnet) subagents reviewed and approved both with no blockers. All 33 findings from the full reviews are now resolved.

Verification on `main` after both merges: `scripts/verify.ps1` exit 0. Results: 729 .NET tests, 0 warnings; 417 `@moav/client` and 58 `@moav/demo` tests; Playwright 2/2; smoke test matched. The reviewers' non-blocking notes are recorded as follow-ups on T-14 and T-15.

## Addendum 3 (2026-12-23): all follow-ups

All remaining follow-ups were fixed in three waves, each task implemented by Codex in its own worktree:

- **Wave 1** (Gemini-reviewed):
  - T-16: C# SDK.
  - T-17: TypeScript SDK, including the new `onConnectionStateChange` event.
  - T-18: Provider A.
  - T-19: ingestion core.
  - T-20: gateway.
- **Wave 2:** T-21: ESLint 10 with Vue linting; the demo uses the connection-state event; a file-backed catalog e2e; Aspire `AddViteApp`; GitHub Actions CI on Ubuntu and Windows with Node 20 and 24. The orchestrator fixed 2 moderate `minimatch` advisories with `npm audit fix`.
- **Wave 3:** T-22: the gateway publishes an OpenAPI document; the TypeScript REST types are generated from it, with a drift check in `npm test`; `Provider:CatalogPath` is wired through gateway configuration. This reverses the earlier OpenAPI deferral.

Verification on `main`: `scripts/verify.ps1` exit 0. Results: 754 .NET tests, 0 warnings; 440 `@moav/client` and 59 `@moav/demo` tests; Playwright 2/2; smoke test matched with both PowerShell and Bash.

The first hosted CI run passed 4 of 5 jobs. Verify on Ubuntu with Node 24 failed with exit code 2, most likely one .NET test; diagnosing it needs the job log, which requires an authenticated `gh`.

Not done by design: the stale `agent/T-01..T-03` branches (the user's call), and the locked `C:\Workspaces\wt-T-*` folders (manual deletion).

## M2 complete (2026-12-23)

M2 covered domain rules, provider conformance, controlled time and quality fixtures, and three fake sources:

- **Implementation:** T-23 to T-28 (Codex), reviewed by Gemini.
- **Milestone gate:** Codex returned NOT READY, with 6 high, 7 medium and 2 low findings (`.agents/reviews/M2-gate-review.md`). All were fixed in T-30 to T-32.
- **Exit evidence:** T-29 recorded it in `docs/implementation/roadmap.md` and `requirements.md`.
- **Gate on main:** 951 .NET tests with 0 warnings, 525 `@moav/client` and 59 `@moav/demo` tests, Playwright 2/2, smoke test matched.

New projects: `tests/Moav.Provider.Conformance.Tests` and `providers/Moav.Provider.Demo`.

## M3 complete (2026-12-24)

M3 covered SQLite history: storage, recording, raw reads, retention and coverage, restoration, the history REST API and feasibility:

- **Implementation:** T-33 to T-40 (Codex), reviewed by Gemini. T-40 was reviewed by Claude as a fallback, because its first diff was too large for Gemini.
- **Milestone gate:** Codex returned NOT READY, with 7 high, 7 medium and 2 low findings (`.agents/reviews/M3-gate-review.md`). Fixed in T-41 and T-42; H1, the missing feasibility evidence, was resolved by T-40.
- **Feasibility evidence:** `docs/implementation/evidence/m3/` holds compact summaries. Raw load output goes to the ignored `artifacts/history-load/`. The recorder capacity default was raised to 2,048, the capacity at which the target load passes.
- **Related fix:** T-51 removed a 2.6 s catalog-compilation wait from gateway shutdown, the likely cause of the intermittent Linux CI failure.
- **Gate on main:** 1,082 .NET tests with 0 warnings, 526 `@moav/client` and 59 `@moav/demo` tests, Playwright 2/2, smoke test matched.

## M4 complete (2026-12-24)

M4 covered history pagination, report routing and replacement, aggregation, SignalR report delivery, streaming export, C# and TypeScript SDK history APIs, and reconnect recovery:

- **Implementation:** T-43 to T-50 (Codex for T-43 to T-49; Claude Sonnet for T-50).
- **Related fixes:** T-51 (slow shutdown) and T-60 (aggregate cancellation).
- **Milestone gate:** Codex returned NOT READY, with 1 critical, 11 high, 8 medium and 1 low finding (`.agents/reviews/M4-gate-review.md`). These were fixed in T-61 to T-63 (Codex, each cut off by the usage limit), then checked by Claude (`.agents/reviews/M4-fix-check.md`). Claude found 18 fixed and 3 partial; the 3 partial ones were fixed in T-64 and T-65 (Claude). H11, the missing exit evidence, was resolved by T-50.
- **New process:** Claude now implements while Codex is at its usage limit, under a budget guard (ROADMAP-RUN.md).
- **Gate on main:** 1,293 .NET tests with 0 warnings, 562 `@moav/client` tests (1 parity driver skipped by design) and 59 `@moav/demo` tests, Playwright 2/2, smoke test matched.

## M5 complete (2026-12-24)

M5 covered the durable request lifecycle: operation contracts, the SQLite request ledger, bounded dispatch with cancellation and deadlines, idempotent admission, the REST API, the runtime and notifications, C# and TypeScript request handles, and crash and parity evidence:

- **Implementation:**
  - T-52 to T-56 (Claude Sonnet, during a Codex limit);
  - T-57 and T-58 (Codex);
  - T-59 (started by Codex, finished by Claude);
  - T-66 (Claude; test ledger isolation).
- **Milestone gate:** Codex returned NOT READY, with 6 high, 11 medium and 2 low findings (`.agents/reviews/M5-gate-review.md`). Fixed in T-75 to T-77 (Codex). Claude's follow-up check (`M5-fix-check.md`) found 17 fixed and 1 partial; that one, M8, was fixed in T-78 (Claude). H6, the crash and parity exit gate, was resolved by T-59.
- **Gate on main:** 1,594 .NET tests with 0 warnings, 582 `@moav/client` tests (1 parity driver skipped by design) and 59 `@moav/demo` tests, Playwright 2/2, smoke test matched.

## M6 complete (2026-12-25)

M6 covered the gateway's current report and schema reads, NuGet and npm packaging with `Moav.Provider.Testing`, typed reads, a bounded cache and recovery parity in both SDKs, the shared BFF subscription manager, isolated package examples, the reference BFF, and exit evidence:

- **Implementation:** T-67 to T-74. Claude did T-67 to T-73; T-74 was started by Codex and finished by Claude.
- **Milestone gate:** Codex returned NOT READY, with 6 high, 7 medium and 2 low findings (`.agents/reviews/M6-gate-review.md`), including the operations-catalog fixture and silent readiness problems. Fixed in T-87 to T-89 (Codex, with Claude as fallback).
- **Gate on main:** 1,977 .NET tests with 0 warnings; SDK, demo, Playwright and smoke all green.

## M7 complete (2026-12-25)

M7 delivered the deterministic simulation library, per-source health, provider and diagnostics routes with SDK access, synthetic UAV A and B, the ground station, the benchmark provider, the combined composition, and the source-isolation walkthrough with exit evidence:

- **Implementation:** T-79 to T-86. Claude did almost all of it; Codex did T-80 in part.
- **Milestone gate:** Codex returned NOT READY, with 6 high, 6 medium and 1 low finding (`.agents/reviews/M7-gate-review.md`). Fixed in T-98 and T-99 (started by Codex, finished by Claude after Codex hit its weekly limit), with H5, H6 and M6 fixed in T-86.
- **Gate on main:** 2,262 .NET tests; SDK, demo, Playwright (10) and smoke all green.
- **Codex's weekly limit** means it is unavailable until Dec 30. Claude implements the remaining work and Gemini reviews it.

## M8 complete: full demo (2026-12-25)

M8 delivered the demo foundation (shell, design tokens, shared session store, e2e harness), the live, history, operations and sources workspaces, the headless three-source acceptance walkthrough, UI polish with seven-workflow Playwright coverage, axe accessibility checks and screenshot evidence (`docs/implementation/m8-screenshots/`), and the exit record and demo runbook:

- **Implementation:** T-90 to T-97, all by Claude. T-96 (polish) used Opus with frontend-design guidance.
- **Milestone gate:** Codex was unavailable, so the review was split.
  - **Backend:** Gemini reported 5 findings; a Claude verification rejected all 5.
  - **UI:** a Claude Opus read-only review found 1 high, 4 medium and 10 low findings, fixed in T-108. A fix check confirmed all of them fixed.
  - **Gemini's limits:** the free tier could not review the large UI diff (quota) and hallucinated two findings, so it remains the per-task reviewer only.
- **Gate on main:** 2,408 .NET tests; SDK, demo, Playwright and smoke all green.

## M9 complete: roadmap V1 scope done (2026-12-26)

M9 delivered production hardening and release evidence: load, endurance and process-kill harness (`scripts/load/`),
resource ceilings, Compose deployment with volumes and a non-root image, telemetry export, coverage gates, CI jobs for
load, endurance, coverage and the Compose-served demo, and the exit record:

- **Implementation:** T-100 to T-106 and T-109 (Claude), then the gate fixes T-110 to T-117 (Claude Sonnet) and the
  exit T-107. Gemini reviewed every task; Codex was on its weekly limit throughout.
- **Milestone gate:** a Claude Opus read-only review returned NOT READY: 1 critical, 3 high, 4 medium and 4 low findings
  (`.agents/reviews/M9-gate-review.md`). The critical finding: history lost 67 to 74% of reports at the supported
  sustained rate.
  - **Fixes:** T-110 (C1, H1), T-111 (M1 to M3, L1 to L3), T-113 and T-115 (H2), T-112 (M4) and T-107 (H3, L4).
  - **Fix check** (`.agents/reviews/M9-fix-check.md`): every finding is fixed except H3, which is honestly recorded.
    The check's doc-accuracy points were corrected: result files committed, two-hour wording, coverage doc, and smoke
    burst loss ceilings lowered from 85% and 94% to 5%.
- **Extra work found during M9:**
  - T-114: comboboxes with no accessible name, found by the Compose-served Playwright run.
  - T-116: a UI glow-up of every workspace, with refreshed screenshots.
  - T-117: a recovery test that assumed timing; the SDK ordering is correct.
  - A debug hook that executed SQL from an environment variable was removed (T-113).
- **Release evidence** (`docs/implementation/evidence/m9/`), all on one Windows 11 machine, nothing else running:
  - **History:** no lost history or unexplained loss in any run, including the peak burst.
  - **Coverage:** branch coverage meets its targets: core about 92.7% (90%), C# SDK about 88% (85%).
  - **Containers:** Compose smoke (12 steps) and the Compose-served demo Playwright suite (6/6) passed.
  - **8-hour `--release` run:** **failed** only on the 20-series one-hour query (p95 2.0 to 2.4 s in 84 of 96
    windows). Memory, database and WAL were flat, and every other target passed.
  - **After T-115:** a 2-hour confirmation met every latency target in all 24 windows, with the series query at
    522 to 571 ms. **The 8-hour run was not repeated after T-115.**
- **Known limits (recorded, not fixed):**
  - A first (cold-cache) 20-series query costs about 2 s.
  - Gateway startup on a 5 GiB database takes about 3 minutes.
  - Effective-time and source-time aggregate queries over an hour were not measured.
  - No CI run of the new jobs has been observed (`gh` is not signed in here).
- **Gate on main:** 2,704 .NET tests with 0 warnings; SDK, demo (269), Playwright (32) and smoke all green.

### Roadmap status

M0 to M9 are complete. M10 is optional and after V1, so it was not started. Before a V1 release:

- Repeat the 8-hour `--release` run on the current build.
- Decide whether the cold-query and startup limits are acceptable.
- Watch the first CI runs of the load, endurance and compose jobs.
