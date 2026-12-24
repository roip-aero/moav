Both scripts now accept the options in the verify commands, but **I couldn't run either one**, so no packages have been produced or checked. This session requires approval for `node scripts/...` commands and nobody can grant it. From the worktree root, please run:

```
node scripts/pack-m6.mjs --output artifacts/m6/packages
node scripts/check-package-metadata.mjs --input artifacts/m6/packages --self-test
```

**Changes this round**
- **Packer:** takes `--output <dir>`, default `artifacts/m6/packages`, and exits 1 with a `Packing failed: …` message.
- **Checker:** takes `--input <dir>` (replacing `--dir`) and `--self-test`. The self-test breaks in-memory copies of each packed artifact and fails if any rule misses the breakage. It doesn't modify the files on disk.
- **Tests:** `PackageMetadataTests.cs` uses `--input` and has two new `--self-test` cases.
- **`.gitignore`:** no change needed, since `artifacts/` was already ignored.

**Verify results**

| Command | Result |
|---|---|
| Build `Moav.Provider.Testing` (Release) | passed, 0 warnings |
| Conformance tests | 107/107 passed |
| Architecture tests | 104/104 passed |
| `npm run build --workspace @moav/client` | passed |
| `pack-m6.mjs` | **not run** (needs approval) |
| `check-package-metadata.mjs --self-test` | **not run** directly (needs approval) |
| `npm run lint`, `npm run format:check`, `npm test` | passed (client 582 passed, 1 skipped; demo 59 passed) |
| `dotnet format --verify-no-changes` on the six .NET projects I own | passed |

**Acceptance criteria**
- **One packing command, five artifacts, 0.1.0, no publishing:** implemented, but not verified by a real pack.
- **Provider testing library:** `Moav.Provider.Testing` builds, and the conformance suite that uses it passes.
- **Dependency rules:** the architecture tests pass. The check on real packed metadata still needs the pack run.
- **npm tarball and NuGet contents:** the rules are tested against invented archives only. The real archives and the ESM import check haven't been checked.
- **Failure on a wrong version or missing file:** covered by passing tests. `package-lock.json` had no changes this round.
- **For the orchestrator:** add `src/Moav.Provider.Testing/Moav.Provider.Testing.csproj` to `Moav.slnx`. It needs no new NuGet packages.

Nothing was committed or pushed.
