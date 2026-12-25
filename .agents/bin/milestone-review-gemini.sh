#!/usr/bin/env bash
# Usage: .agents/bin/milestone-review-gemini.sh <M> <base-commit> <part-name> "<pathspecs>" [extra-file]
# Gemini read-only milestone-gate review of one area (used while Codex is unavailable) -> .agents/reviews/<M>-gate-<part>.md
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"; M="$1"; B="$2"; PART="$3"; PATHS="$4"; cd "$ROOT"
P=.agents/context/$M-gate-$PART-prompt.txt; D=.agents/context/$M-gate-$PART.diff
cat > $P <<PR
Milestone gate review for $M, area "$PART" (findings only; do not edit any files). $M is defined by the tasks with milestone "$M" in .agents/TASKS.json (their acceptance criteria), docs/implementation/roadmap.md (the $M exit criteria) and docs/specification/. The diff of this area since the $M plan is on stdin. Read the surrounding code with your file tools when you need context.
Report: (1) crashes or unobserved exceptions; (2) data-correctness bugs: wrong, stale, duplicated, misattributed or silently lost data; (3) races, leaks and lifecycle bugs; (4) $M requirement or acceptance gaps; (5) for UI: broken states, accessibility failures, misleading displays, and anything that would embarrass a live demo.
Only report concrete, verifiable defects; no style nits.
Output Markdown with sections Critical, High, Medium and Low, one "### <ID>. <title>" heading per finding (IDs C1, H1, M1, L1 ...), each with a file:line, a concrete failure scenario and a minimal fix. End with a line "**$M $PART verdict: READY**" or "**$M $PART verdict: NOT READY** — <reason>".
PR
[ -n "${5:-}" ] && cat "$5" >> $P
git diff $B HEAD -- $PATHS > $D
for attempt in 1 2 3; do
  if cat $D | timeout 1200 .agents/bin/gemini-run.sh -m "${GEMINI_GATE_MODEL:-gemini-3.5-flash-lite}" --approval-mode plan -o text -p "$(cat $P)" > .agents/reviews/$M-gate-$PART.md 2> .agents/reviews/$M-gate-$PART.log && grep -q "verdict" .agents/reviews/$M-gate-$PART.md; then break; fi
  echo "[gate] $M $PART attempt $attempt failed; retrying in 90s"; sleep 90
done
grep -E "^### |verdict" .agents/reviews/$M-gate-$PART.md
