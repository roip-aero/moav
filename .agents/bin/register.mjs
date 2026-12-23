// Usage: node .agents/bin/register.mjs <M>  - appends the tasks from .agents/context/<M>-tasks.json to TASKS.json
import fs from 'node:fs';
const M = process.argv[2]; const p = '.agents/TASKS.json'; const j = JSON.parse(fs.readFileSync(p, 'utf8'));
const s = fs.readFileSync(`.agents/context/${M}-tasks.json`, 'utf8'); const plan = JSON.parse(s.slice(s.indexOf('{'), s.lastIndexOf('}') + 1));
let n = Math.max(...j.tasks.map(t => +t.id.slice(2))) + 1; const map = {};
for (const t of plan.tasks) map[t.key] = 'T-' + n++;
for (const t of plan.tasks) { const id = map[t.key];
  j.tasks.push({ id, key: t.key, milestone: M, title: t.title, owner: 'codex', reviewer: 'gemini', reviewer_fallback: 'claude',
    depends_on: (t.depends_on || []).map(k => map[k]), status: 'pending', retries: 0, wave: t.wave, branch: `agent/${id}-${t.key}`, worktree: `../wt-${id}`,
    adr_refs: ['docs/decisions/README.md', '.agents/context/architecture.md', `.agents/context/roadmap-map.md#milestone-${M.toLowerCase()}`],
    files: t.files, needs_projects: t.needs_projects || [], needs_packages: t.needs_packages || [],
    acceptance_criteria: [...t.acceptance_criteria, 'Do not edit Moav.slnx or Directory.Packages.props: list needed projects/packages in the summary (the orchestrator adds them)'],
    verify: t.verify }); }
j[`${M.toLowerCase()}_notes`] = plan.notes; fs.writeFileSync(p, JSON.stringify(j, null, 2) + '\n');
for (const t of j.tasks.filter(t => t.milestone === M)) console.log(t.id, 'w' + t.wave, t.key, 'deps:', t.depends_on.join(',') || '-');
