Implemented T-26 and left the changes uncommitted.

- Added shared fixtures covering 83 logical-value cases, quality timelines, and catalog identity.
- Added xUnit and Vitest tests exercising both SDKs’ decoding paths.
- Fixed TypeScript validation discrepancies for negative-zero integers and timestamps outside representable UTC bounds.
- Preserved generated REST types and OpenAPI drift checks.

**Verification passed**

| Check | Result |
|---|---|
| Release build | Zero warnings or errors |
| C# client tests | 263 passed |
| TypeScript client tests | 525 passed |
| Demo tests | 59 passed |
| Formatting, lint, and OpenAPI drift | Passed |

No new projects or packages are required. `Moav.slnx` and `Directory.Packages.props` remain untouched. Full operation-schema and package conformance remain deferred as requested.