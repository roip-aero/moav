#!/usr/bin/env bash
# Usage: .agents/bin/run-task.sh <task-id> [extra-instructions-file]
# Creates the worktree if needed, runs Codex, then the task's verify commands (tests 3x), and prints a compact report.
# Exit codes: 0 ok, 3 Codex usage limit (see LIMIT line), 1 verification failure.
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"; ID="$1"; EXTRA="${2:-}"
T="node $ROOT/.agents/bin/task.mjs"; export MSBUILDDISABLENODEREUSE=1
WT_REL="$($T get "$ID" worktree)"; BR="$($T get "$ID" branch)"
cd "$ROOT"; [ -d "$WT_REL" ] || git worktree add -q -b "$BR" "$WT_REL" main 2>/dev/null || git worktree add -q "$WT_REL" "$BR"
WT="$(cd "$WT_REL" && pwd -W)"
grep -qE '"(npm|node)' <<<"$($T get "$ID" verify)" && (cd "$WT" && npm ci >/dev/null 2>&1)
if [ "$($T get "$ID" owner 2>/dev/null)" = claude ]; then bash "$ROOT/.agents/bin/claude-impl.sh" "$ID" $EXTRA; else bash "$ROOT/.agents/bin/codex-impl.sh" "$ID" $EXTRA; fi
LIM="$(grep -ioE "usage limit.*try again at [^.]*(AM|PM)|(usage|session|5-hour|weekly) limit reached[^.]*" "$ROOT/.agents/reviews/$ID-impl.log" | tail -1)"
if [ -n "$LIM" ] && ! git -C "$WT" status --short | grep -q .; then echo "LIMIT $ID: $LIM"; exit 3; fi
[ -n "$LIM" ] && echo "WARN $ID: Codex hit the usage limit after making changes: $LIM"
cd "$WT"; rc=0
node -e 'for (const c of JSON.parse(require("fs").readFileSync(process.argv[1],"utf8")).tasks.find(t=>t.id===process.argv[2]).verify||[]) console.log(c)' "$ROOT/.agents/TASKS.json" "$ID" > .verify-cmds.txt
while IFS= read -r c; do
  n=1; grep -qE "dotnet test|npm (run )?test|vitest|playwright" <<<"$c" && n=3
  for i in $(seq 1 $n); do
    out="$(eval "$c" 2>&1)"; s=$?
    summary="$(grep -E "total:|failed:|Tests  |passed \(|Warning\(s\)|Error\(s\)|✖|problems|error [A-Z]+[0-9]+" <<<"$out" | sort -u | head -6 | tr '\n' ' ')"
    echo "[$s] $c :: $summary"; [ $s -ne 0 ] && { rc=1; grep -E "error|fail|Fail|FAIL" <<<"$out" | head -15; break; }
  done
done < .verify-cmds.txt
rm -f .verify-cmds.txt; git add -A -N . 2>/dev/null; echo "DIFF $ID: $(git diff --stat | tail -1)"; exit $rc
