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
# gemini_review <out> <log> <max-attempts> [model args...]
# Gemini free tier caps input tokens per minute: serialize Gemini reviews and retry on failure.
gemini_review() {
  local out="$1" log="$2" max="$3"; shift 3
  local lock="$ROOT/.agents/reviews/.gemini.lock"
  until mkdir "$lock" 2>/dev/null; do sleep 10; done
  local attempt
  for attempt in $(seq 1 "$max"); do
    echo "[review] $ID gemini attempt $attempt ${*:-default model}"
    if ( cd "$WT" && cat "$DIFFFILE" | timeout 900 "$ROOT/.agents/bin/gemini-run.sh" "$@" --approval-mode plan -o text -p "$(cat "$PROMPTFILE")" ) > "$out" 2> "$log" && [ -s "$out" ]; then
      rmdir "$lock" 2>/dev/null || true; return 0
    fi
    [ "$attempt" -lt "$max" ] && { echo "[review] $ID gemini failed or timed out (attempt $attempt), retrying in 70s"; sleep 70; }
  done
  echo "[review] $ID gemini failed (see $log)"; rmdir "$lock" 2>/dev/null || true; return 1
}
GEMINI_MODEL="${GEMINI_MODEL:-gemini-3.5-flash-lite}"
if [ "$REVIEWER" = "codex" ]; then
  # Advisory second opinion from Gemini (user decision 2026-12-21): runs in parallel, never decides the verdict.
  ADV_PID=""
  if [ "${ADVISORY_GEMINI:-1}" = "1" ]; then
    ADV_OUT="$ROOT/.agents/reviews/$ID-gemini-advisory.md"
    ( gemini_review "$ADV_OUT" "$ROOT/.agents/reviews/$ID-gemini.log" 3 -m "$GEMINI_MODEL" ) &
    ADV_PID=$!
  fi
  { cat "$PROMPTFILE"; echo; echo '----- DIFF -----'; cat "$DIFFFILE"; } | codex exec --skip-git-repo-check -C "$WT" -s read-only -o "$OUT" - > "$ROOT/.agents/reviews/$ID-review.log" 2>&1
  if [ -n "$ADV_PID" ]; then
    if wait "$ADV_PID"; then echo "[review] $ID gemini advisory written to $ID-gemini-advisory.md"; else echo "[review] $ID gemini advisory unavailable"; fi
  fi
else
  gemini_review "$OUT" "$ROOT/.agents/reviews/$ID-review.log" 5 -m "$GEMINI_MODEL" || true
fi
rm -f "$DIFFFILE" "$PROMPTFILE"
if head -n 3 "$OUT" | grep -qx 'APPROVED'; then echo "[review] $ID APPROVED"; else echo "[review] $ID BLOCKERS"; fi
