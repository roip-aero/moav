#!/usr/bin/env bash
# Usage: .agents/bin/review.sh <task-id>
# Runs the task's reviewer model read-only on the worktree diff; writes .agents/reviews/<id>-findings.md in the main repo.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"
ID="$1"; T="node $ROOT/.agents/bin/task.mjs"
WT="$(cd "$ROOT" && cd "$($T get "$ID" worktree)" && pwd -W)"
REVIEWER="$($T get "$ID" reviewer)"; BASE="$(node -p "JSON.parse(require('fs').readFileSync(process.argv[1], 'utf8')).base_branch" "$ROOT/.agents/TASKS.json")"
OUT="$ROOT/.agents/reviews/$ID-findings.md"; mkdir -p "$ROOT/.agents/reviews"
DIFFFILE="$(mktemp)"; PROMPTFILE="$(mktemp)"
git -C "$WT" add -A -N . >/dev/null 2>&1 || true
git -C "$WT" diff "$(git -C "$WT" merge-base "$BASE" HEAD)" -- . ':(exclude)package-lock.json' > "$DIFFFILE"
$T prompt "$ID" review > "$PROMPTFILE"
echo "[review] $ID by $REVIEWER, diff $(wc -l < "$DIFFFILE") lines"
if [ "$REVIEWER" = "codex" ]; then
  { cat "$PROMPTFILE"; echo; echo '----- DIFF -----'; cat "$DIFFFILE"; } | codex exec --skip-git-repo-check -C "$WT" -s read-only -o "$OUT" - > "$ROOT/.agents/reviews/$ID-review.log" 2>&1
else
  ( cd "$WT" && cat "$DIFFFILE" | "$ROOT/.agents/bin/gemini-run.sh" --approval-mode plan -o text -p "$(cat "$PROMPTFILE")" ) > "$OUT" 2> "$ROOT/.agents/reviews/$ID-review.log"
fi
rm -f "$DIFFFILE" "$PROMPTFILE"
if head -n 3 "$OUT" | grep -qx 'APPROVED'; then echo "[review] $ID APPROVED"; else echo "[review] $ID BLOCKERS"; fi
