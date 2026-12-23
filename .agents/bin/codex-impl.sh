#!/usr/bin/env bash
# Usage: .agents/bin/codex-impl.sh <task-id> [extra-instructions-file]
# Dispatches Codex headlessly (workspace-write sandbox, network allowed for restore) inside the task worktree.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"
ID="$1"; EXTRA="${2:-}"; T="node $ROOT/.agents/bin/task.mjs"
WT="$(cd "$ROOT" && cd "$($T get "$ID" worktree)" && pwd -W)"
LOG="$ROOT/.agents/reviews/$ID-impl.log"; LAST="$ROOT/.agents/reviews/$ID-impl-summary.md"
echo "[codex] implementing $ID in $WT"
{ $T prompt "$ID" implement; if [ -n "$EXTRA" ]; then echo; echo "ADDITIONAL INSTRUCTIONS (this round):"; cat "$EXTRA"; fi; } | codex exec --approve-for-me --skip-git-repo-check -C "$WT" \
  -c sandbox_workspace_write.network_access=true -o "$LAST" - > "$LOG" 2>&1
echo "[codex] $ID finished with exit $?"
