T-68 is implemented and the gates I could run pass, but **I have not run the packing command end to end**. The permission mode refused `node scripts/pack-m6.mjs` and `dotnet pack`. So no real `.nupkg` or `.tgz` has been produced or verified. Before accepting the task, run this and expect it to end with "Packed and verified version 0.1.0":

```
node scripts/pack-m6.mjs
```

**Acceptance criteria**

| Criterion | Status |
| --- | --- |
| One command makes 4 NuGet packages and 1 npm tarball, all versioned from 0.1.0, publishing nothing | Written (`scripts/pack-m6.mjs`, optional `--suffix preview.1`), **not run** |
| `Moav.Provider.Testing` extracted, with deterministic diagnostics, and used by the existing suite | Done and tested. A controlled provider, synthetic UAV A and the combined demo provider pass; 10 kinds of broken provider each report their expected code |
| Dependency checks for the testing library, examples and packed metadata | Done and tested. Each package has an allowlist, so anything unlisted is rejected |
| Archive contents: ESM, declarations, source maps, Node >=20, `net10.0`, XML docs, README, no stray files | Checker written and tested on synthetic archives. On real build output, the npm imports and source maps look right and the two DLLs I checked had no local path. **Real archives not inspected** |
| Checker exits nonzero on a version mismatch or missing file; lockfile in sync | Done and tested. No dependencies changed, so `package-lock.json` is unchanged |

**Test results**
- **.NET (Release):** Architecture 102/102, Conformance 107/107, Client 314 passed and 2 skipped. There were no build errors.
- **npm:** `npm test` passed (client 582 passed and 1 skipped, demo 59 passed). `lint` and `format:check` are clean.
- **Format:** `dotnet format --verify-no-changes` is clean for all the projects I touched.

**Files changed**
- **New:** `src/Moav.Provider.Testing/`, `scripts/pack-m6.mjs`, `scripts/check-package-metadata.mjs`, READMEs for the three existing NuGet packages, and new tests in both test projects.
- **Updated:** the three existing package `.csproj` files, `Sources.cs`, `ProviderTests.cs`, `ContractTests.cs`, the dependency rules and checker, both changelogs, and the npm `package.json` and `tsconfig.build.json`.
- **Removed:** `Harness/ProviderRun.cs`, replaced by the library's `ProviderUnderTest`.
- **npm package:** it now includes its changelog and no longer ships declaration maps, which pointed at files outside the package.

**For the orchestrator**
- Add `src/Moav.Provider.Testing/Moav.Provider.Testing.csproj` to `Moav.slnx`. No new NuGet packages are needed in `Directory.Packages.props`.
- The new metadata tests call `node`, so `dotnet test` on the architecture project now needs Node on PATH.

**Limits**
- The testing library doesn't compile JSON Schemas, because it may not depend on the gateway's validator. Callers can plug one in through `SchemaValidator`, as the conformance tests do.
- There is no isolated NuGet restore test, and nothing was run on Node 20.
