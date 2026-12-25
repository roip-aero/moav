**T-106 is not finished: I couldn't run `node scripts/coverage.mjs`, so the .NET coverage fix is untested and I set no thresholds.** The command needs a permission approval that this session never got; `--self-test` was refused the same way.

**Why the .NET groups failed:** the merged Cobertura report contains no branch data at all. Every line says `branch="False"` and there is no `condition-coverage`. Windows paths aren't the cause, since the script already converts backslashes before matching.

**The attempted fix:** I added `scripts/coverage.settings.xml` to switch on static instrumentation, and `scripts/coverage.mjs` now passes it with the test output DLLs. This is a hypothesis: I found no documentation saying it records branches.

**To finish:** approve or run `node scripts/coverage.mjs` (the last run took roughly 8 minutes, going by report timestamps).
- **If percentages appear:** any .NET group below target goes into `scripts/coverage-gates.json` at its measured value rounded down, listed as not met.
- **If it still says "no branches":** I'd try `coverlet` as a local tool in place of `dotnet-coverage`.

**Slow-consumer test:** I hardened it against a likely race, though I didn't reproduce your 12.4 s failure. The test moved the fake clock once, possibly before a delivery loop had started its 50 ms timer, which would leave the loop waiting until the 10 s hang guard. It now advances in 50 ms steps until the batch arrives, at most 5 s of fake time. The assertions and the 11 s blocked-send step are unchanged. It hasn't been rerun under coverage.

| Check | Result |
|---|---|
| `dotnet build` (Gateway tests, Release) | 0 warnings, 0 errors |
| `dotnet test` (Gateway tests, Release) | 479 passed, 2 skipped, 0 failed |
| `dotnet format --verify-no-changes` | clean |
| `npm run lint`, `npm run format:check` | clean |
| `npm test` | passed (client 712 passed, 1 skipped; demo 268 passed) |
| `node scripts/coverage.mjs` and `--self-test` | **not run** |

| Acceptance criterion | Status |
|---|---|
| Coverage of the four groups | **Not met.** TypeScript was 86.59% against 85% in your run; the three .NET groups are unmeasured. |
| Thresholds and open shortfalls | **Not done.** `coverage-gates.json` records none, so a .NET group below target would fail the run. |
| Clean-installation check | Unchanged and not run this round. |
| CI workflow | Unchanged this round, not run. |
| Endurance workflow | Unchanged this round, not run. |
| `Moav.slnx` and `Directory.Packages.props` | Not edited; nothing to add. |

I also couldn't read `C:/Workspaces/moav/.agents/GOAL.md`, which is outside the allowed directories; I did read `architecture.md`. There is no `T-106-findings.md`. Nothing was committed.
