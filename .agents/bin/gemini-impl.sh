#!/usr/bin/env bash
# Usage: .agents/bin/gemini-impl.sh <task-id> [extra-instructions-file]
# Dispatches Gemini CLI headlessly (auto-approve tools) inside the task worktree to implement a task or a fix round.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"
ID="$1"; EXTRA="${2:-}"; T="node $ROOT/.agents/bin/task.mjs"
WT="$(cd "$ROOT" && cd "$($T get "$ID" worktree)" && pwd -W)"
LOG="$ROOT/.agents/reviews/$ID-gemini-impl.log"; LAST="$ROOT/.agents/reviews/$ID-gemini-impl-summary.md"
PROMPT="$($T prompt "$ID" implement)"
[ -n "$EXTRA" ] && PROMPT="$PROMPT

ADDITIONAL INSTRUCTIONS (this round):
$(cat "$EXTRA")"
PROMPT="$PROMPT

When finished, print a concise report: files changed, commands run with their results, anything not done."
echo "[gemini] implementing $ID in $WT (${GEMINI_MODEL:-gemini-3.5-flash-lite})"
( cd "$WT" && timeout "${GEMINI_IMPL_TIMEOUT:-5400}" "$ROOT/.agents/bin/gemini-run.sh" -m "${GEMINI_MODEL:-gemini-3.5-flash-lite}" --approval-mode yolo -o text -p "$PROMPT" ) > "$LAST" 2> "$LOG"
echo "[gemini] $ID finished with exit $?"
