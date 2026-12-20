#!/usr/bin/env node
// Tiny TASKS.json helper. Usage:
//   node .agents/bin/task.mjs ready                 -> ids whose deps are done and status pending|needs_fix
//   node .agents/bin/task.mjs get <id> [field]      -> JSON of task or field
//   node .agents/bin/task.mjs set <id> <field> <v>  -> set field (v parsed as JSON if possible)
//   node .agents/bin/task.mjs summary               -> id status owner reviewer retries
//   node .agents/bin/task.mjs prompt <id> <kind>    -> kind = implement | review
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const file = path.join(root, '.agents', 'TASKS.json');
const db = JSON.parse(fs.readFileSync(file, 'utf8'));
const byId = (id) => db.tasks.find((t) => t.id === id) ?? (() => { throw new Error(`no task ${id}`); })();
const [cmd, id, field, value] = process.argv.slice(2);
const bullets = (a) => a.map((x) => `- ${x}`).join('\n');
switch (cmd) {
  case 'ready': {
    const done = new Set(db.tasks.filter((t) => t.status === 'done').map((t) => t.id));
    console.log(db.tasks.filter((t) => ['pending', 'needs_fix'].includes(t.status) && t.depends_on.every((d) => done.has(d))).map((t) => t.id).join(' '));
    break;
  }
  case 'get': { const t = byId(id); const v = field ? t[field] : t; console.log(typeof v === 'string' ? v : JSON.stringify(v, null, 2)); break; }
  case 'set': {
    const t = byId(id); let v = value; try { v = JSON.parse(value); } catch { /* keep string */ }
    t[field] = v; fs.writeFileSync(file, JSON.stringify(db, null, 2) + '\n'); console.log(`${id}.${field} = ${JSON.stringify(v)}`); break;
  }
  case 'summary': for (const t of db.tasks) console.log([t.id, t.status.padEnd(11), t.owner.padEnd(6), t.reviewer.padEnd(6), `retries=${t.retries}`, t.title].join('  ')); break;
  case 'prompt': {
    const R = root.replace(/\\/g, '/');
    const t = byId(id);
    if (field === 'implement') {
      console.log(`Implement task ${t.id}: ${t.title}.
You are working in an isolated git worktree of the Moav repository on branch ${t.branch}.
Read ${R}/.agents/GOAL.md and ${R}/.agents/context/architecture.md (absolute paths in the main checkout; the "Orchestrator decisions" section is binding and newer than any copy in this worktree), and these ADR/spec references: ${t.adr_refs.join(', ')}.
Files you own (do not touch anything else): ${t.files.join(', ')}.
NEVER edit Moav.slnx or Directory.Packages.props: build/test your projects by path (dotnet build <csproj>, dotnet test <csproj>); if you need a NuGet package not centrally declared, use VersionOverride on the PackageReference.
Acceptance criteria:
${bullets(t.acceptance_criteria)}
If ${root.replace(/\\/g, "/")}/.agents/reviews/${t.id}-findings.md exists (absolute path, outside this worktree), fix every listed blocker in it first.
Write tests first where the docs require it. Use only invented synthetic data.
Before finishing run: dotnet build and dotnet test for your projects (-c Release, warnings are errors), dotnet format <csproj> --verify-no-changes, and for npm work: npm run lint, npm run format:check, npm test. Fix failures. Do NOT commit; leave changes in the working tree. End with a short summary of files changed and test results.`);
    } else {
      console.log(`REVIEW ONLY - DO NOT EDIT ANY FILES.
Review task ${t.id}: ${t.title}, in the Moav repository (current directory is the task worktree; you may read any file).
Check it against ${R}/.agents/GOAL.md and ${R}/.agents/context/architecture.md (absolute paths in the main checkout; "Orchestrator decisions" are binding and newer than any copy in the worktree) and the ADR/spec references: ${t.adr_refs.join(', ')}.
Acceptance criteria:
${bullets(t.acceptance_criteria)}
The full diff against the base branch is provided on stdin / below and is complete: review primarily from it. Read at most a few additional files (for example a spec section or an interface the diff uses), never whole directories, to stay within API rate limits.
Output ONLY Markdown. If there are blockers, output a bulleted list of blockers (bugs, edge cases, ADR/spec violations, unmet acceptance criteria, missing tests), each with file path and a concrete fix. Do not list style nits or optional suggestions as blockers; put non-blocking notes under a final "Notes (non-blocking)" heading.
If there are ZERO blockers, the first line of your output must be exactly: APPROVED`);
    }
    break;
  }
  default: console.error('unknown command'); process.exit(2);
}
