The coverage check now works and exits 0, in 9 min 40 s. The C# SDK misses its 85% target, and core only sometimes reaches 90%. All changes are uncommitted in the worktree.

**Coverage (last passing run, Windows)**

| Group | Measured | Target | Status |
| --- | --- | --- | --- |
| Domain, ordering, quality and request lifecycle | 90.06% (1052/1168) | 90% | **Not reliably met**, floor 89 |
| C# SDK core and recovery | 80.26% (1903/2371) | 85% | **Open shortfall**, floor 80 |
| TypeScript SDK core and recovery | 86.59% (2254/2603) | 85% | Met |
| Application services | 87.46% (1130/1292) | 80% | Met |

- **Core:** it measured 89.81% on one run and 90.06% on the next, so treat it as open. A run at or above 90% prints "remove it from the shortfalls"; don't, or low runs will fail.
- **C# SDK:** one run measured 80.09%, only 2 branches above its floor.
- **Linux:** CI runs coverage on Ubuntu, where the numbers may differ from these. Check the first CI run against both floors.

**Acceptance criteria**
- **Coverage gates:** .NET collection now uses coverlet, because `dotnet-coverage` produced no branch data. Generated code is excluded, and all 8 `--self-test` cases pass.
- **Shortfalls:** both are recorded in `scripts/coverage-gates.json`. Closing them needs more tests in files this task doesn't own.
- **Clean installation:** `verify-clean.mjs` passed, including both SDK consumers, and removed its directory. It tested committed HEAD `61c79fd`, not these uncommitted changes.
- **CI workflow (`ci.yml`) and endurance (`endurance.yml`):** unchanged this round. Neither has run on GitHub. I didn't run the Aspire, Playwright, compose or load smoke steps locally this round, and no endurance run.

**Other checks**
- **Gateway tests:** the Release build had 0 warnings, 479 tests passed with 2 skipped, and `dotnet format` was clean.
- **npm:** `lint`, `format:check` and `test` passed (712 TypeScript SDK and 268 demo tests, 1 skipped).

**Files changed this round**
- `scripts/coverage.mjs`: uses coverlet and reads its file paths.
- `scripts/coverage-gates.json`: records the two floors.
- `dotnet-tools.json`: adds `coverlet.console` 10.1.1, matching the entry in the main checkout, which this worktree didn't have.
- `scripts/coverage.settings.xml`: deleted. Git still has it staged as added, so stage the deletion when committing.

**For the orchestrator:** no new projects or NuGet packages are needed. The `dotnet-coverage` tool entry is now unused and can be removed.

That was my wait command for the clean-installation run finishing. It adds nothing new: the run passed, as reported above, and the summary stands.
