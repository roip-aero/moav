T-85 is implemented and the .NET checks pass, but I couldn't run `npm run lint`, `npm run format:check` or `npm test` to completion. This worktree has no `node_modules`, and `npm ci` needed an approval I didn't get. Lint and format check stopped because `eslint` and `prettier` weren't found. `npm test` passed its first 2 tests, then stopped because `typescript` wasn't found, so the OpenAPI drift check didn't run. I changed no TypeScript or API types, but please run `npm ci` and those three commands before merging. Nothing is committed.

| Check | Result |
| --- | --- |
| `dotnet build Moav.slnx -c Release` | 0 warnings, 0 errors |
| `dotnet test --solution Moav.slnx -c Release` | 2216 passed, 0 failed, 4 skipped (parity, crash-child and replay helpers) |
| Conformance project, rerun | 135/135 |
| `dotnet format --verify-no-changes`, on the solution and the 4 touched projects | clean |

**By acceptance criterion**
- **PRV-01:** all six provider types and `Provider:Dataset` work. Demo defaults to `demo.combined`. `--validate-config` tests cover each type and the bad values.
- **DEMO-01:** Demo now composes the real A (simulation dataset), B and station. It publishes three origins and three entities, keeping each source's ID and revision.
- **Merged catalog:** operations and their schemas are included, and each listed kind of catalog error fails before readiness, with a test.
- **ADR-004 routing:** operations, session generations and diagnostics go only to the owning source. Unknown or mismatched origins are rejected, and a station scenario change leaves both UAV sequences unchanged.
- **Isolation:** a paused, interrupted, faulted or blocked source doesn't stall the others. Per-source order holds and queues stay bounded.
- **Reset:** new values become current even when synthetic time rewinds, and late reports from the old session don't replace them.
- **Conformance:** the suite runs against the real A, B and station, alone and combined. Fakes remain where a test injects faults.
- **Gateway startup:** every type reaches ready with catalog, current values and health readable. Benchmark has 5,000 signals.
- **Provider names:** a test checks that they appear only in `Composition/`.

**For the orchestrator:** no new packages or projects are needed, and `Moav.slnx` and `Directory.Packages.props` are unchanged.

**Files changed**
- `providers/Moav.Provider.Demo`: `DemoProvider.cs`, `CombinedCatalog.cs`
- `src/Moav.Gateway`: `Composition/` (`ProviderOptions`, `ProviderComposition`, `ConfigValidation`), `Runtime/GatewayRuntime.cs`, the `.csproj`
- Tests: gateway config, startup and provider-name tests; conformance catalog, contract, isolation and ingestion tests and their harness

**Worth a look in review**
- **Reset fix:** I removed a wrapper that always reported session generation 1, which would have broken resets for A's simulation dataset.
- **Configuration choices:** `CatalogPath` is rejected for Demo, station and benchmark, and so is Demo with the fixture dataset. `Seed`, `IntervalMs` and `Dataset` are silently ignored where they don't apply.
- **Seeds:** in Demo, B uses A's seed plus 1 when a seed is set.
- **Replaced test:** the fake-based concurrent-burst ordering test is now a test against the real providers.
- **Enum values:** adding the new types shifted the numeric value of `SyntheticUavA` in `ProviderType`.
