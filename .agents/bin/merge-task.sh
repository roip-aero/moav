#!/usr/bin/env bash
# Serialize merges and gates across concurrently running waves.
LOCKD="$(cd "$(dirname "$0")/../.." && pwd -W)/.agents/.main.lock"; until mkdir "$LOCKD" 2>/dev/null; do sleep 15; done; trap 'rmdir "$LOCKD" 2>/dev/null' EXIT
# Usage: .agents/bin/merge-task.sh <task-id>  - commits the task's owned paths in its worktree, merges into main (--no-ff),
# marks it done, removes the worktree and branch. Refuses if files outside the owned globs changed.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"; ID="$1"; T="node $ROOT/.agents/bin/task.mjs"
WT="$(cd "$ROOT" && cd "$($T get "$ID" worktree)" && pwd -W)"; BR="$($T get "$ID" branch)"; TITLE="$($T get "$ID" title)"
cd "$WT"; git reset -q
set -f; for g in $(node -e 'for(const f of JSON.parse(require("fs").readFileSync(process.argv[1],"utf8")).tasks.find(t=>t.id===process.argv[2]).files)console.log(f)' "$ROOT/.agents/TASKS.json" "$ID"); do
  git add -A -- ":(glob)$g" 2>/dev/null || true
  git ls-files --deleted -z -- ":(glob)$g" | xargs -0 -r git rm -q --cached -- 2>/dev/null || true; done; set +f
OUTSIDE="$(git status --short | grep -vE '^[AMDR] ' || true)"; [ -n "$OUTSIDE" ] && { echo "UNOWNED CHANGES in $ID:"; echo "$OUTSIDE"; exit 2; }
git diff --cached --quiet && { echo "$ID: nothing to commit"; exit 2; }
git commit -q -m "$ID: $TITLE ($( [ "$(node "$(dirname "$0")/task.mjs" get "$ID" owner)" = claude ] && echo Claude || echo Codex )-implemented)

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
cd "$ROOT"; git merge --no-ff -q "$BR" -m "Merge $ID: $TITLE

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
$T set "$ID" status '"done"' >/dev/null
git worktree remove --force "$WT" 2>/dev/null || true; git worktree prune; git branch -D -q "$BR"
echo "MERGED $ID ($(git log --oneline -1 | cut -c1-60))"
