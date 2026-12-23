#!/usr/bin/env bash
# Usage: .agents/bin/decompose.sh <milestone e.g. M3>  - Codex (read-only) proposes tasks -> .agents/context/<M>-tasks.json
set -uo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd -W)"; M="$1"; cd "$ROOT"
cat > .agents/context/$M-decompose-prompt.txt <<P
You are the planning engineer for milestone $M of this repository. Do not edit any files.
Read: .agents/context/roadmap-map.md (section "Milestone $M"), docs/implementation/roadmap.md, docs/implementation/requirements.md, the spec sections that the map cites, .agents/context/architecture.md and docs/decisions/README.md. Also read the current code (src/, providers/, tests/, packages/, apps/, contracts/, scripts/) to see what earlier milestones already built.
Decompose $M into 3 to 8 implementation tasks, each sized for one Codex session (roughly 300 to 1500 changed lines).
Hard rules:
- Tasks in the same wave have DISJOINT file globs. Later waves may depend on earlier ones.
- Moav.slnx and Directory.Packages.props are orchestrator-owned: no task lists them, but a task may name a new project or package it needs.
- Every task has concrete, deterministic, testable acceptance criteria that cite requirement IDs and spec sections, and exact verification commands (dotnet build/test on specific csproj files, npm scripts).
- The last task updates docs/implementation/roadmap.md ($M exit notes) and the docs/implementation/requirements.md status cells and test counts.
- If $M involves the demo UI (apps/demo), include UI-polish acceptance criteria and Playwright checks: a clear layout, empty, loading and error states, accessibility (roles, labels, contrast), and responsive behaviour.
Output ONLY a JSON object: {"milestone":"$M","notes":"<short risks and ambiguities>","tasks":[{"key":"${M,,}-<slug>","title":"...","wave":1,"files":["glob",...],"needs_projects":[],"needs_packages":[],"depends_on":["${M,,}-..."],"acceptance_criteria":["..."],"verify":["command"]}]}
P
codex exec --skip-git-repo-check -C . -s read-only -o .agents/context/$M-tasks.json - < .agents/context/$M-decompose-prompt.txt > .agents/reviews/$M-decompose.log 2>&1
L="$(grep -ioE "usage limit.*try again at [0-9: ]+(AM|PM)?" .agents/reviews/$M-decompose.log | tail -1)"; [ -n "$L" ] && { echo "LIMIT $M: $L"; exit 3; }
node -e 'const s=require("fs").readFileSync(process.argv[1],"utf8");const j=JSON.parse(s.slice(s.indexOf("{"),s.lastIndexOf("}")+1));console.log("notes:",j.notes);for(const t of j.tasks)console.log(`w${t.wave} ${t.key}: ${t.title}\n   files: ${t.files.join(", ")}\n   needs: ${[...(t.needs_projects||[]),...(t.needs_packages||[])].join(", ")||"-"} | deps: ${(t.depends_on||[]).join(",")||"-"} | ACs ${t.acceptance_criteria.length}`)' .agents/context/$M-tasks.json
