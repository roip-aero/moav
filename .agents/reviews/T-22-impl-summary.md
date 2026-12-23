Implemented T-22, reversing the earlier OpenAPI deferral.

- Gateway publishes `/openapi/v1.json` with all nine REST routes and wire-compatible schemas.
- Generated TypeScript REST types replace handwritten equivalents while preserving runtime validation.
- `npm test` checks for generated-type drift.
- `Provider:CatalogPath` now supports appsettings, environment variables, and command-line overrides.

**Verification passed**

| Check | Result |
|---|---|
| Release builds | 0 warnings, 0 errors |
| Gateway tests | 126 passed × 3 |
| Provider tests | 56 passed × 3 |
| npm tests | 499 passed × 3 |
| .NET format, ESLint, Prettier, npm build | Passed |

Updated gateway, provider, client, tests, lockfile, and development documentation. Both new NuGet dependencies use `VersionOverride` pending centralization.

No commits made. Architecture context and shared .NET project files remain untouched.