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
# Review only the task's owned paths, so merged-in dependencies from unmerged branches are not re-reviewed.
mapfile -t SPECS < <(node -e 'for (const f of JSON.parse(require("fs").readFileSync(process.argv[1],"utf8")).tasks.find(t=>t.id===process.argv[2]).files) if (f!=="package-lock.json") console.log(":(glob)"+f)' "$ROOT/.agents/TASKS.json" "$ID")
git -C "$WT" diff "$(git -C "$WT" merge-base "$BASE" HEAD)" -- "${SPECS[@]}" > "$DIFFFILE"
$T prompt "$ID" review > "$PROMPTFILE"
echo "[review] $ID by $REVIEWER, diff $(wc -l < "$DIFFFILE") lines"
if [ "$REVIEWER" = "codex" ]; then
  { cat "$PROMPTFILE"; echo; echo '----- DIFF -----'; cat "$DIFFFILE"; } | codex exec --skip-git-repo-check -C "$WT" -s read-only -o "$OUT" - > "$ROOT/.agents/reviews/$ID-review.log" 2>&1
else
  # Gemini free tier caps input tokens per minute: serialize Gemini reviews and retry on HTTP 429.
  LOCK="$ROOT/.agents/reviews/.gemini.lock"
  until mkdir "$LOCK" 2>/dev/null; do sleep 10; done
  trap 'rmdir "$LOCK" 2>/dev/null || true' EXIT
  for attempt in 1 2 3 4 5; do
    # Attempts 1-2 use the CLI default model; later attempts fall back to a model with its own free-tier quota.
    MODEL_ARGS=(); [ "$attempt" -ge 3 ] && MODEL_ARGS=(-m "${GEMINI_FALLBACK_MODEL:-gemini-3.5-flash-lite}")
    echo "[review] $ID gemini attempt $attempt ${MODEL_ARGS[*]:-default model}"
    if ( cd "$WT" && cat "$DIFFFILE" | timeout 900 "$ROOT/.agents/bin/gemini-run.sh" "${MODEL_ARGS[@]}" --approval-mode plan -o text -p "$(cat "$PROMPTFILE")" ) > "$OUT" 2> "$ROOT/.agents/reviews/$ID-review.log" && [ -s "$OUT" ]; then break; fi
    if [ "$attempt" -lt 5 ]; then
      echo "[review] $ID gemini failed or timed out (attempt $attempt), retrying in 70s"; sleep 70
    else
      echo "[review] $ID gemini failed (see $ID-review.log)"; break
    fi
  done
fi
rm -f "$DIFFFILE" "$PROMPTFILE"
if head -n 3 "$OUT" | grep -qx 'APPROVED'; then echo "[review] $ID APPROVED"; else echo "[review] $ID BLOCKERS"; fi
