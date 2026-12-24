T-59 is finished and uncommitted in the worktree. Every gate command I could run passes. I could not run `verify.ps1` as a script (it needs an approval I can't get here), so I ran its main steps individually.

**Why verify failed** (both problems were in the test code, not the product):
- **`before` crash case:** it resubmitted work and returned while the dispatcher was still running, so deleting the temp folder sometimes hit a locked `requests.db`. It now waits for that work, stops the dispatcher and asserts it ran exactly once.
- **Format step:** `CrashTests.cs` had CRLF line endings, which would also have failed `verify.ps1`.

**Results**
- **.NET:** 1,590 passed, 0 failed, 4 skipped. The build has zero warnings and the format check passes.
- **Vitest:** 635 passed, 0 failed, 1 skipped. Lint, format check and npm build pass.
- **Gateway tests:** three consecutive runs, each 281 passed and 2 skipped.

**Acceptance criteria**

| Criterion | How it is met |
| --- | --- |
| Child-process crash harness (OPS-01, OPS-02) | `CrashTests.cs` kills a child at each required boundary and checks identity, state, event order and provider call count. I added a kill during the provider call. |
| Recovery behavior (OPS-02) | Uncommitted work disappears, accepted work runs once, uncertain work becomes `Indeterminate` without rerunning, and terminal records can't be rewritten. Overdue and incompatible cases are included. Waits are bounded and processes and temp files are cleaned up. |
| C# and TypeScript parity (OPS-01, OPS-03) | Both run the cases in `scripts/requests/parity.json`. I added the missing `requests-parity.test.ts`. |
| Transition coverage table (OPS-02, OPS-03) | In `evidence/m5/README.md`. Branch coverage is marked unmeasured, because no coverage collector is configured. |
| Full gate and counts | Per-project and per-workspace counts are in the evidence file and `requirements.md`. Earlier milestone counts are unchanged. |
| Roadmap and requirements | OPS-01 and OPS-02 passed, OPS-03 partial until M7, DOC-01 links the M5 evidence. M4, M6 and M8 rows are unchanged. |
| `Moav.slnx` and `Directory.Packages.props` | Not edited. No new projects or packages are needed. |
| Gate finding H6 | Addressed by the crash harness, parity tests and evidence record. |

**Check before merging**
- **CI claim:** the roadmap status line says M0 to M5 are verified in CI, as you asked. I couldn't check GitHub Actions. The same line says the T-59 additions have only passed locally.
- **Steps not run:** `verify.ps1` as a script, a separate `dotnet restore` (the build restores) and `npm ci` (I used the existing install).
- **SDK difference:** the C# watch only signals that something changed and the app reads REST, while the TypeScript watch delivers the request details. This matches the current C# contract, so I recorded it rather than changing either.
- **Untested path:** the TypeScript watch's pruning after 500 completions (M8 in the fix check) still has no test. The file for it is outside what I may edit.
