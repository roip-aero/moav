**T-106 is written but not verified.** Four of your six verify commands needed an approval this session couldn't get, so `coverage.mjs` and `verify-clean.mjs` have never run.

| Verify command | Result |
| --- | --- |
| `node scripts/coverage.mjs --self-test` | **Not run** (approval required); checked only by reading the code |
| `node scripts/coverage.mjs` | **Not run** (approval required) |
| `node scripts/verify-clean.mjs` | **Not run** (approval required) |
| `powershell.exe … -File scripts/verify.ps1` | **Not run** (approval required) |
| `npm run lint` | Pass |
| `npm run format:check` | Pass |

`npm test` also passes: 2 root tests, 712 client tests (1 skipped) and 268 demo tests. I didn't run `dotnet build`, `dotnet test` or `dotnet format` directly; I changed no C# code.

**Before merging**
1. Run the four commands above.
2. Record any .NET shortfalls. `scripts/coverage-gates.json` is empty because I couldn't measure .NET, so any .NET group below target will fail the run. For each one, add its measured value rounded down, for example `"shortfalls": { "core": 87 }` (an invented number). The keys are `core`, `csharpSdk` and `application`. List them in the task report as not met.
3. Merge T-105 first, or the `load-smoke` job and the endurance workflow will fail: `scripts/load` isn't on this branch.

**By acceptance criterion**
- **Coverage script:** written, with fixtures for the pass and fail cases. TypeScript SDK coverage is **86.59%** (2254/2603) against 85%, so it's met. I measured it with the new `npm run test:coverage`, not through `coverage.mjs`. The three .NET groups are unmeasured.
- **Shortfall gating:** implemented as you described. No .NET shortfalls are recorded yet.
- **Clean installation:** `verify-clean.mjs` gives the clone its own home folder, caches and browser download, and allows only nuget.org and the public npm registry. It needs Node 24 and checks only committed code.
- **CI:** the existing jobs are unchanged. I added coverage, Aspire distributed tests, Playwright, Compose, load smoke and clean installation, with read-only permissions and nothing published. None of it has run on GitHub.
- **Endurance:** the new `endurance.yml` runs the two-hour test weekly or on demand. The eight-hour test is manual only and needs a self-hosted runner, because GitHub-hosted jobs stop at six hours. Both upload their results.
- **Solution and package files:** no projects or NuGet packages to add.

**Choices to check**
- **Group boundaries:** "ordering, quality and request lifecycle" covers the `Ingestion`, `Live`, `Requests/Admission` and `Requests/Execution` folders of `Moav.Application`. The rest of that project counts as application services.
- **Excluded tests:** coverage skips the AppHost, BFF and architecture test projects.

I also reformatted `dotnet-tools.json`, which was failing the format check. `verify.ps1` and `verify.sh` are unchanged.
