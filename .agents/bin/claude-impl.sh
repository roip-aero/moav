#!/usr/bin/env bash
# Usage: .agents/bin/claude-impl.sh <task-id> [extra-instructions-file]
# Dispatches Claude Code headlessly (Sonnet, edits plus build/test commands only) inside the task worktree.
# Used when Codex is at its usage limit; the orchestrator checks the Claude plan budget before dispatching.
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"
ID="$1"; EXTRA="${2:-}"; T="node $ROOT/.agents/bin/task.mjs"
WT="$(cd "$ROOT" && cd "$($T get "$ID" worktree)" && pwd -W)"
LOG="$ROOT/.agents/reviews/$ID-impl.log"; LAST="$ROOT/.agents/reviews/$ID-impl-summary.md"
MODEL="${CLAUDE_IMPL_MODEL:-sonnet}"
echo "[claude] implementing $ID in $WT with $MODEL"
{ $T prompt "$ID" implement; if [ -n "$EXTRA" ]; then echo; echo "ADDITIONAL INSTRUCTIONS (this round):"; cat "$EXTRA"; fi
  echo; echo "Work only inside $WT. Do not commit, push, or change git branches."; echo "The orchestrator runs the task verify commands EXACTLY as listed (same paths, same script arguments). Before finishing, run every one of them yourself and make each pass; do not rename projects or change script interfaces away from them."; echo "End with a concise summary per acceptance criterion."; } > "$ROOT/.agents/reviews/$ID-claude-prompt.txt"
mapfile -t VERIFY_TOOLS < <(node -e 'for(const v of JSON.parse(require("fs").readFileSync(process.argv[1],"utf8")).tasks.find(t=>t.id===process.argv[2]).verify||[])console.log("Bash("+v+":*)")' "$ROOT/.agents/TASKS.json" "$ID")
( cd "$WT" && claude -p --model "$MODEL" --add-dir "$ROOT/.agents/reviews" --add-dir "$ROOT/.agents/context" --permission-mode acceptEdits --output-format text \
    --allowedTools "Read" "Edit" "Write" "Glob" "Grep" "Skill" "${VERIFY_TOOLS[@]}" "Bash(dotnet build:*)" "Bash(dotnet test:*)" "Bash(dotnet format:*)" "Bash(dotnet run:*)" "Bash(npm run:*)" "Bash(npm test:*)" "Bash(npx vitest:*)" "Bash(npx tsc:*)" "Bash(node scripts/:*)" "Bash(git status:*)" "Bash(git diff:*)" "Bash(ls:*)" \
    < "$ROOT/.agents/reviews/$ID-claude-prompt.txt" ) > "$LAST" 2> "$LOG"
rc=$?; cat "$LAST" >> "$LOG"
echo "[claude] $ID finished with exit $rc"
