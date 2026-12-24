T-72 is written, but **not fully verified**: the package smoke runner has never run. This session held `node <script>`, `node --test` and `npm start` for approval, and I didn't work around that.

**Please run these before merging** (needs Node 24, `npm ci`, Playwright Chromium, and access to nuget.org and the npm registry):

```sh
node --test scripts/m6-package-probes/
node scripts/m6-package-smoke.mjs --node20 <path-to-node20>
```

Expect to fix some bugs on the first run.

**What did pass**
- **Examples:** C# selection tests 7/7, TypeScript selection tests 6/6.
- **C# end to end:** the walkthrough ran against a real gateway, including an operation that reached `succeeded`.
- **Provider probe:** passes using in-repo project references, and its deliberately broken provider is caught.
- **Repo checks:** `npm test` (669 passed, 1 skipped, plus 59 demo), lint, format check, architecture tests 104/104, and `dotnet format` on the three new projects. Release builds had no warnings.
- **Review findings:** I saw no `T-72-findings.md` to address.

**By acceptance criterion**

| Criterion | What's in place | Verified |
|---|---|---|
| **Runnable examples** | C# and TypeScript cover discovery, current values, both streams, history and an operation. No fixture IDs in their source. | C# yes. TypeScript type-checked and unit-tested only, **not run against a gateway**. |
| **Isolated packaging** | Packs under a unique version, installs outside the repo with `Moav.*` from the local feed only, checks package origins, and checks that a missing package fails. | **No** |
| **Provider probe** | Controlled provider plus the public conformance check. | In-repo only, not from packages |
| **Comparison with shared fixtures** | Compares observations by provider slot, plus schemas, history and the operation result. | **No.** Golden values come from a real C# run. |
| **Browser and Node** | Chromium probe, Node 24 consumer, optional `--node20`. | **No.** Only Node 24 is installed here. |
| **Failures and cleanup** | Nonzero exit, timeouts, leaked-process check, temp removal, JSON summary, no publishing. | **No** |

**Two things to follow up outside this task**
- `contracts/fixtures/requests/operations-catalog.json` rejects every report from synthetic UAV A: its schema forbids `readings.y`. The gateway still reports ready and logs nothing about the rejections. I left it alone and added `contracts/fixtures/m6-examples/catalog.json`.
- The gateway also reports ready when it can't open its history and request databases. It only logs the problem.

**Files added** (no existing files changed, nothing committed)
- `examples/README.md`, `examples/dotnet/**`, `examples/typescript/**`
- `scripts/m6-package-smoke.mjs`, `scripts/m6-example-host.mjs`, `scripts/m6-browser-smoke.mjs`, `scripts/m6-package-probes/**`
- `contracts/fixtures/m6-examples/{catalog,expected}.json`

**For the orchestrator**
- Add to `Moav.slnx`:
  - `examples/dotnet/Moav.Examples.Console/Moav.Examples.Console.csproj`
  - `examples/dotnet/Moav.Examples.Console.Tests/Moav.Examples.Console.Tests.csproj`
  - `scripts/m6-package-probes/provider/Moav.Probes.Provider.csproj`
- No new NuGet packages are needed.
