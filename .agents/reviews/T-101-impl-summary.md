T-101 is done: all five verify commands passed on each of 3 runs, and nothing is committed. No round-2 findings file exists, so this round's only change was in `ResourceCeilingTests.cs`. The signal-ceiling test now sets `Gateway:MaxEntities` to 501, and it still checks that the limit is accepted and one above is refused, at both 500 and 2000.

| Check | Result (same on all 3 runs) |
| --- | --- |
| Gateway build, Release | 0 warnings, 0 errors (run once) |
| Gateway tests | 429 passed, 2 skipped, 0 failed |
| Application tests | 598 passed |
| Architecture tests | 113 passed |
| `npm test --workspace @moav/client` | 712 passed, 1 skipped, OpenAPI drift check passed |
| `dotnet format --verify-no-changes` | clean on the Gateway and Application projects and their test projects (run once) |

I didn't run `npm run lint` or `npm run format:check`, because no npm files changed.

**Acceptance criteria**
- **Origin allowlist:** requests with no `Origin`, loopback origins and configured origins are accepted. Other origins get 403 on `/api/v1`, hub negotiate and the WebSocket upgrade, and health probes ignore the origin. Covered by `OriginAllowlistTests`.
- **Catalog ceilings:** exactly 100 entities and 100,000 stream identities are accepted, and one more is refused with the limit named. Invalid limit values fail with their option path. Covered by `CatalogLimitsTests` and `ValidateConfigTests`.
- **Configuration precedence:** `PrecedenceTests` checks that each later source overrides the earlier ones.
- **`--validate-config`:** every provider type exits 0 with valid settings and creates no database. Invalid origin, ceiling, profile, path or catalog exits 1 with the option path.
- **Benchmark profile:** `Sustained` and `Peak` reach `BenchmarkOptions.Profile`. Supplying a profile for another provider type fails at `Provider:Profile`.
- **Projects and packages:** the orchestrator doesn't need to add any, and `Moav.slnx` and `Directory.Packages.props` are unchanged.

**Files changed**
- `src/Moav.Application/Catalog/`: `CatalogCompiler.cs`, `CatalogLimits.cs` (new)
- `src/Moav.Gateway/Composition/`: `ConfigValidation.cs`, `GatewayComposition.cs`, `ProviderComposition.cs`, `ProviderOptions.cs`, `GatewayOptions.cs` (new), `OriginFilter.cs` (new)
- `src/Moav.Gateway/appsettings.json`
- `tests/Moav.Application.Tests/Catalog/CatalogLimitsTests.cs` (new)
- `tests/Moav.Gateway.Tests/Configuration/`: `OriginAllowlistTests.cs`, `PrecedenceTests.cs`, `ValidateConfigTests.cs` (all new)
- `tests/Moav.Gateway.Tests/ResourceCeilingTests.cs`
