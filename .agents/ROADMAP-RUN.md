# Roadmap run (M2 → M9), started 2026-12-23

The user asked for the whole roadmap:

> build the full roadmap as an orchestrator and team lead of Gemini and chatGpt. make sure the process doesn't stop until the roadmap is complete - monitor available token and schedule tasks until completed. in addition make sure the ui is polished and ready for the full demo

This file is the orchestrator's run-book. **After any context summary, re-read this file and `.agents/TASKS.json` before acting.**

## Scope

- Milestones M2 to M9 from `docs/implementation/roadmap.md`. M10 is optional and comes after V1, so it is **not** in scope unless the user asks.
- **UI polish:** the Vue demo (`apps/demo`) must be polished and ready for the M8 full demonstration and its seven end-to-end workflows. Use the `frontend-design` skill guidance for the polish task(s). Verify with Playwright screenshots.

## Team and roles

| Role | Who | Notes |
| --- | --- | --- |
| Orchestrator and team lead | Claude, this session | Plans, dispatches, triages reviews, merges, verifies, reports. Writes little code. |
| Implementer | Codex CLI (`.agents/bin/codex-impl.sh <id> [extra-file]`) | Every task |
| Context mapping | Gemini CLI (`.agents/bin/gemini-run.sh`, model `gemini-3.5-flash-lite`) | Doc-only reading, up to about 200k input tokens per minute |
| Reviewer | Gemini (`review.sh`, reviewer `gemini`) for diffs under about 3k lines; Claude Sonnet subagent otherwise, or when Gemini fails | Always a different model from the implementer |
| Milestone gate | Codex full read-only review at the end of each milestone | Findings: Critical and High fixed before the next milestone; Medium and Low as follow-up tasks inside the run |

## Policies (from GOAL.md, user decisions)

- **No shared files:** no two concurrent tasks may modify the same file. Run up to 5 Codex tasks in parallel. Worktrees go in `../wt-<id>`, on branches `agent/<id>-<slug>`.
- **Retry cap:** 3 fix rounds, then one extra round. After that, merge unless a crash or data-correctness bug remains; for those, do targeted fix rounds with regression tests.
- **Merge gate on main:** after every merge batch, run `bash .agents/bin/gate.sh`. It runs verify, e2e and smoke in a separate `../wt-verify` worktree, because the user may run the demo from the main checkout, which locks `node_modules`. Never stop the user's processes. Push to origin/main after each green milestone merge batch (the user approved pushing).
- **Orchestrator owns `Moav.slnx` and `Directory.Packages.props`:** add new projects and centralize package versions there after merges.
- **Never commit** the user's `docs/architecture/Moav-V1.pptx`, `moav-v1.html` or `~$Moav-V1.pptx`.
- **Windows:** use `MSBUILDDISABLENODEREUSE=1`. Worktree folders may be locked after removal; ignore that.

## Limits and scheduling

- **Codex usage limit:** `.agents/reviews/<id>-impl.log` contains "usage limit … try again at HH:MM". Then:
  - record it in TASKS.json `open_items`;
  - schedule a one-shot CronCreate at the reset time plus 3 minutes, with the resume prompt below;
  - meanwhile do non-Codex work: Gemini mapping, Claude reviews, verification.
- **Gemini quota (429/503):** retry after 70 s (`review.sh` does this); fall back to a Claude reviewer.
- **Claude limits:** check `mcp__ccd_session_mgmt__get_usage`. Above 85% of the 5-hour window, delegate less and schedule a resume after the reset.
- **Heartbeat:** a recurring CronCreate (hourly) fires the resume prompt, so the run continues even if a background notification was missed.
- **Keep awake:** `mcp__ccd_host__request_keep_awake` (session_idle). Re-request it after it lapses.
- **Resume prompt:** "Roadmap run heartbeat: re-read .agents/ROADMAP-RUN.md and .agents/TASKS.json, check running background jobs and agent limits, and continue the roadmap run from its current state. If everything is in progress, do nothing."

## Procedure per milestone

1. **Map:** Gemini maps the milestone's requirements to `.agents/context/M<n>-map.md`, covering requirement IDs, spec sections, acceptance evidence and dependencies.
2. **Decompose:** Codex (read-only) proposes tasks with disjoint file globs and testable acceptance criteria. The orchestrator checks and edits the proposal, then adds the tasks to TASKS.json with the field `milestone`.
3. **Implement to merge:** run `bash .agents/bin/run-wave.sh <ids...>` in the background. It covers implement, verify, format, review, merge, slnx, gate and push, and prints one STATUS line per task. Then handle LIMIT (schedule a resume), VERIFY_FAIL (rerun with fix notes) and BLOCKERS (rerun with the findings) results. Up to 5 parallel tasks per wave.
4. **Verify:** build, lint and tests in each worktree.
5. **Review:** cross-model review.
6. **Merge and gate:** run `bash .agents/bin/merge-task.sh <id>` for each approved task (it commits only the owned paths that exist and refuses unowned changes), then `bash .agents/bin/gate.sh`, then push.
7. **Milestone gate:** Codex full review of the milestone scope. Fix Critical and High; record the rest as follow-ups and fix them as a final wave of the milestone.
8. **Record evidence:** update `docs/implementation/roadmap.md` (exit notes) and `requirements.md` (status cells, test counts) in a docs task, plus an addendum in `.agents/FINAL-REPORT.md`.
9. **Status update:** brief the user (tasks done and open by agent).

## State

The live state is `.agents/TASKS.json`: tasks carry `milestone`, `status`, `owner`, `reviewer`, `wave`, plus `open_items`. Current milestone: see `current_milestone` in TASKS.json.

## Claude as an implementer during Codex limits (user directive, 2026-12-24)

"Use Claude (you) to open the codex bottle neck but notice that you also manage codex and don't run out yourself"

- **When:** only while Codex is at its usage limit, or for urgent work blocked by one. Set the task's `owner` to `claude`. `run-task.sh` then dispatches `claude-impl.sh`, which runs headless Claude Code with Sonnet inside the task worktree: edits plus build and test commands only, no commits.
- **Review:** a Claude-implemented task is reviewed by Gemini, with Codex as the fallback, never by Claude.
- **Budget guard:** before each Claude dispatch, check `get_usage`. Dispatch only while the 5-hour window is under 60% and the weekly limit is under 65%, with at most 2 Claude tasks in parallel. Above either level, stop Claude implementation and keep the remaining budget for orchestration. The orchestrator's own context and the merge, gate and schedule work always come first.
- **Hand-back:** when Codex resets, hand new tasks back to Codex (owner `codex`). Claude finishes any task already in flight.
