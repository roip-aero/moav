T-101 is implemented, but **one verify command fails**: `dotnet test` on `Moav.Gateway.Tests` has 2 failures, and fixing them means editing a file I wasn't allowed to touch.

**What needs your decision**

`ResourceCeilingTests.One_request_is_accepted_at_the_signal_ceiling_and_refused_one_above` (both cases) loads **501 entities**. The new 100-entity default refuses that catalog, as required, and the test log shows exactly that error. The fix I propose is one line in `tests/Moav.Gateway.Tests/ResourceCeilingTests.cs`:

```csharp
var settings = new Dictionary<string, string?> { ["Gateway:MaxEntities"] = "501" };
```

I haven't run the tests with this change.

**Verify results**

| Command | Result |
| --- | --- |
| Build `Moav.Gateway` (Release) | Passed, 0 warnings |
| `Moav.Gateway.Tests` | **427 passed, 2 failed**, 2 skipped |
| `Moav.Application.Tests` | 598 passed |
| `Moav.Architecture.Tests` | 113 passed |
| `npm test --workspace @moav/client` | 712 passed, 1 skipped, no OpenAPI drift |
| `dotnet format --verify-no-changes` (4 projects) | Clean |

**Per acceptance criterion**

1. **Origin allowlist:** met. `Gateway:AllowedOrigins` accepts requests with no `Origin` and loopback origins on any port. Other origins get 403 `ORIGIN_NOT_ALLOWED` on `/api/v1` and all hub transports. Health probes are unaffected, and the tests use real Kestrel WebSockets.
2. **Catalog ceilings:** met, apart from the old test above. `Gateway:MaxEntities` and `Gateway:MaxStreamIdentities` default to 100 and 100,000, with both boundaries tested. Stream identities count report streams as well as signal streams, once per entity where the report is entity-scoped.
3. **Configuration precedence:** met. One test covers all four sources for Provider, History and Requests.
4. **`--validate-config`:** met. Every provider type passes without creating a database, and invalid settings exit 1 with the option path. `Ingestion:MaxConnections` is now validated too.
5. **Benchmark profile:** met. `Provider:Profile` reaches `BenchmarkOptions.Profile` and is rejected for other provider types.

**Things to know**

- **No CORS headers:** a configured non-loopback origin isn't refused, but a browser page on a different origin still can't read REST responses. The criteria didn't ask for CORS; decide this if cross-origin browser access is wanted.
- **Directory as `History:Path`:** `--validate-config` rejects it when history is enabled, but a running gateway still starts and degrades only history, as existing tests expect.
- **Tests came after the code,** not before it.

**Files changed**
- `src/Moav.Application/Catalog/`: `CatalogLimits.cs` (new), `CatalogCompiler.cs`
- `src/Moav.Gateway/Composition/`: `GatewayOptions.cs` and `OriginFilter.cs` (new), `GatewayComposition.cs`, `ConfigValidation.cs`, `ProviderOptions.cs`, `ProviderComposition.cs`
- `src/Moav.Gateway/appsettings.json`
- Tests: `tests/Moav.Application.Tests/Catalog/CatalogLimitsTests.cs` and three files in `tests/Moav.Gateway.Tests/Configuration/`

No new projects or packages are needed. Nothing is committed.
