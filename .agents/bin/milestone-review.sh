#!/usr/bin/env bash
# Usage: .agents/bin/milestone-review.sh <M> <base-commit>  - Codex read-only milestone-gate review -> .agents/reviews/<M>-gate-review.md
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"; M="$1"; B="$2"; cd "$ROOT"
cat > .agents/context/$M-gate-prompt.txt <<P
Milestone gate review for $M (findings only; do not edit any files). $M was implemented in the tasks with milestone "$M" in .agents/TASKS.json, which record the acceptance criteria. The $M scope and requirements are in .agents/context/roadmap-map.md (section "Milestone $M"), docs/implementation/roadmap.md, docs/implementation/requirements.md and the spec sections they cite.
Review the full $M change, \`git diff $B HEAD -- src providers tests packages apps contracts scripts\`, in the context of the surrounding code.
Report: (1) crashes or unobserved exceptions; (2) data-correctness bugs: wrong, stale, duplicated, misattributed or silently lost data; (3) races, leaks and durability or transaction bugs; (4) $M requirements or acceptance criteria that are not actually met, or tests that do not prove what they claim; (5) spec or ADR deviations.
Output Markdown with sections Critical, High, Medium and Low, one "### <ID>. <title>" heading per finding (IDs H1, M1, ...). Give each finding a file:line, a concrete failure scenario and a minimal fix. End with "$M exit verdict:" READY or NOT READY, and the reason.
P
[ -n "${3:-}" ] && cat "$3" >> .agents/context/$M-gate-prompt.txt
codex exec --skip-git-repo-check -C . -s read-only -o .agents/reviews/$M-gate-review.md - < .agents/context/$M-gate-prompt.txt > .agents/reviews/$M-gate-review.log 2>&1
L="$(grep -ioE "usage limit.*try again at [^.]*(AM|PM)" .agents/reviews/$M-gate-review.log | tail -1)"; [ -n "$L" ] && { echo "LIMIT $M: $L"; exit 3; }
grep -E "^### |exit verdict" .agents/reviews/$M-gate-review.md
