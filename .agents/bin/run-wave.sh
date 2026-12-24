#!/usr/bin/env bash
# Usage: .agents/bin/run-wave.sh <task-id>... [-- extra-instructions-file]
# For each task, in parallel: Codex implements and verify runs (run-task.sh). Then, for tasks that pass:
# dotnet format on the owned projects, then the cross-model review (review.sh). Approved tasks are merged
# (merge-task.sh), new projects are added to Moav.slnx, the gate runs, and main is pushed when the gate passes.
# Prints one STATUS line per task: LIMIT / VERIFY_FAIL / FORMAT_FAIL / BLOCKERS / MERGED.
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"; cd "$ROOT"; export MSBUILDDISABLENODEREUSE=1
IDS=(); EXTRA=""; while [ $# -gt 0 ]; do [ "$1" = "--" ] && { EXTRA="$2"; break; }; IDS+=("$1"); shift; done
T="node .agents/bin/task.mjs"; R=.agents/reviews
for id in "${IDS[@]}"; do $T set $id status '"in_progress"' >/dev/null; bash .agents/bin/run-task.sh $id $EXTRA > $R/$id-run.out 2>&1 & done; wait
PASS=()
for id in "${IDS[@]}"; do
  if grep -q "^LIMIT " $R/$id-run.out; then echo "STATUS $id LIMIT $(grep '^LIMIT' $R/$id-run.out)"; continue; fi
  if grep -qE "^\[[1-9][0-9]*\]" $R/$id-run.out; then echo "STATUS $id VERIFY_FAIL"; grep -E "^\[[1-9]|failed " $R/$id-run.out | head -8; continue; fi
  WT="$(cd "$($T get $id worktree)" && pwd -W)"; ff=0
  for g in $(node -e 'for(const f of require("./.agents/TASKS.json").tasks.find(t=>t.id===process.argv[1]).files)console.log(f)' $id); do
    d="${g%%\**}"; d="${d%/}"; for c in $(ls "$WT/$d"/*.csproj 2>/dev/null); do dotnet format "$c" --verify-no-changes >/dev/null 2>&1 || { (cd "$WT" && dotnet format "$c" >/dev/null 2>&1); echo "  formatted $c"; ff=1; }; done; done
  PASS+=("$id")
done
for id in "${PASS[@]}"; do $T set $id status '"in_review"' >/dev/null; bash .agents/bin/review.sh $id > $R/$id-review-run.out 2>&1 & done; wait
MERGED=0
for id in "${PASS[@]}"; do
  v=$(grep -oE 'APPROVED$|BLOCKERS$' $R/$id-review-run.out | tail -1)
  if [ "$v" = APPROVED ]; then out=$(bash .agents/bin/merge-task.sh $id 2>&1); echo "$out" | grep -qE "^MERGED" && { echo "STATUS $id MERGED"; MERGED=1; } || { echo "STATUS $id MERGE_FAIL"; echo "$out" | tail -5; }
  else $T set $id status '"needs_fix"' >/dev/null; echo "STATUS $id BLOCKERS ($(grep -oE 'diff [0-9]+ lines' $R/$id-review-run.out))"; fi
done
# Projects that no longer exist leave Moav.slnx; new projects join it (orchestrator-owned).
for c in $(grep -oE "Project Path=\"[^\"]+\"" Moav.slnx | cut -d\" -f2); do [ -f "$c" ] || { sed -i "\#Path=\"$c\"#d" Moav.slnx; echo "  removed $c from Moav.slnx"; }; done
for c in $(git ls-files "*.csproj" | grep -vE "^(examples/dotnet|scripts/m6-package-probes)/"); do grep -q "Path=\"$c\"" Moav.slnx || { f=$( [[ $c == tests/* ]] && echo /tests/ || { [[ $c == providers/* ]] && echo /providers/ || echo /src/; } ); sed -i "s#  <Folder Name=\"$f\">#&\n    <Project Path=\"$c\" />#" Moav.slnx; echo "  added $c to Moav.slnx"; }; done
git add Moav.slnx .agents >/dev/null 2>&1; git commit -q -m "Orchestrator: wave ${IDS[*]} results

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>" >/dev/null 2>&1
if [ $MERGED = 1 ]; then bash .agents/bin/gate.sh 2>&1 | grep -vE "^warning|LF will" | tee $R/gate-last.out; grep -q "GATE PASS" $R/gate-last.out && { git push -q origin main 2>&1 | tail -1; echo "PUSHED $(git log --oneline -1 | cut -c1-50)"; } || echo "GATE FAILED: not pushed"; fi
