Implemented T-47 and fixed F1 on `agent/T-47-m4-streaming-export`. All verification passed. Changes remain uncommitted.

### Acceptance criteria

| Criterion | Result |
|---|---|
| STO-02, HIS-02, API-01 | Added `POST /api/v1/history/export` for CSV and ZIP with validated selections, fixed committed boundaries, attachment headers, and explicit errors. |
| HIS-02 — CSV | Independent parsing verifies exact values, repeated samples, null and absent availability, flags, timestamps, parent identities, escaping, and exclusion of late commits. |
| HIS-02, COV-01 — ZIP | Independent archive validation covers the manifest, scoped catalog, two original schema versions, NDJSON observations, unique parents, coverage, and disclosed parent content. |
| STO-02, COV-01 — retention | Verified one-hour retention, minute checks, the 10,000-row ceiling, WAL accounting, pressure cleanup, partial coverage, and interrupted exports. |
| STO-02, REC-01 — streaming | Verified bounded 256-row pages, cancellation, permit recovery, third-export rejection, and detectable post-header failures. Regenerated OpenAPI types. |
| F1 — cancellation | Fixed the blocked store fake’s cancellation callback race while preserving both assertions. **30 consecutive filtered runs passed, with zero failures.** |

### Verification

- Release builds for all five affected projects passed with zero warnings.
- Application tests passed **362/362**.
- Gateway tests passed **178/178**.
- `dotnet format --verify-no-changes` passed for all five projects.
- npm lint, formatting, OpenAPI drift checks, and **585/585 tests** passed.
- `git diff --check` passed.

Changed 13 files across Contracts, Application export, Gateway endpoints, tests, and generated TypeScript types.

No new projects or NuGet packages are needed. `Moav.slnx` and `Directory.Packages.props` remain untouched.