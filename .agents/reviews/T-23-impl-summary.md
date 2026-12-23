Implemented **T-23** on `agent/T-23-m2-catalog-rules`. All changes remain uncommitted.

### Acceptance criteria

| Criterion | Result |
|---|---|
| Catalog validation | Added synthetic positive and negative fixtures covering identifier boundaries, case sensitivity, origin-scoped entities, ownership, missing revisions, duplicates and dangling references. Invalid catalogs fail before publication. |
| Compatibility | Added pure manifest comparison supporting first publication, metadata and path changes, and rejection of incompatible identity reuse. |
| Extraction | Covered escaped pointers, nested objects, whole arrays, fixed indices, short arrays and zero-signal reports. Wildcards and impossible indices are rejected. |
| Schema validation | Added executable Draft 2020-12 subset cases covering local references, required and nullable fields, enums, types, timestamps, complexity limits and unsupported keywords. External references are rejected before validator preparation. |
| Origin and revision | Compiled report plans retain immutable source revisions through origin-scoped lookup, independently of adapter identity. |
| Test-first development | Preserved resumed work and added two failing regression cases before fixing duplicate schema properties and unreachable indices through local references. |
| Repository constraints | Preserved `demo-a-r1`, dependency direction and file ownership. No solution or central package changes. |

### Verification

| Check | Result |
|---|---|
| Release builds, four projects | Passed, zero warnings or errors |
| Domain tests | 35 passed |
| Application tests | 251 passed |
| `dotnet format --verify-no-changes` | Passed, all four projects |
| npm lint and format check | Passed |
| npm tests | 499 passed |
| `git diff --check` | Passed |

**14 files changed** across catalog compilation, domain compatibility, JSON Pointer extraction, tests and conformance fixtures.

No new projects or NuGet packages are required. No T-23 findings file was present.