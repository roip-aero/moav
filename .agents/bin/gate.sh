#!/usr/bin/env bash
# Serialize merges and gates across concurrently running waves.
LOCKD="$(cd "$(dirname "$0")/../.." && pwd -W)/.agents/.main.lock"; until mkdir "$LOCKD" 2>/dev/null; do sleep 15; done; trap 'rmdir "$LOCKD" 2>/dev/null' EXIT
# Usage: .agents/bin/gate.sh   - runs the main merge gate in a dedicated worktree (../wt-verify),
# so a demo the user runs from the main checkout (which locks node_modules) is never disturbed.
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"; export MSBUILDDISABLENODEREUSE=1
cd "$ROOT"; G="$ROOT/../wt-verify"
if [ -d "$G/.git" ] || [ -f "$G/.git" ]; then git -C "$G" checkout -q --detach main && git -C "$G" reset -q --hard main; else git worktree add -q --detach "$G" main; fi
cd "$G"; echo "gate at $(git log --oneline -1)"
L="$G/.gate.log"; powershell.exe -NoProfile -ExecutionPolicy Bypass -File scripts/verify.ps1 > "$L" 2>&1; v=$?
echo "verify exit: $v"; grep -E "Warning\(s\)|Error\(s\)|total:|failed:|Tests  " "$L" | sort -u | tail -8
[ $v -ne 0 ] && grep -nE "error|FAIL|failed " "$L" | grep -vE " 0 Error|failed: 0" | head -15
npm run test:e2e --workspace @moav/demo > .e2e.log 2>&1; e=$?; echo "e2e exit: $e $(grep -E 'passed|failed' .e2e.log | head -2 | tr '\n' ' ')"
bash scripts/smoke.sh > .smoke.log 2>&1; s=$?; echo "smoke exit: $s $(grep -oE 'C# and TypeScript matched' .smoke.log | head -1)"
[ $v -eq 0 ] && [ $e -eq 0 ] && [ $s -eq 0 ] && echo "GATE PASS" || { echo "GATE FAIL"; exit 1; }
