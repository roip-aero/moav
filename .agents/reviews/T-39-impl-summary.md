Implemented T-39 across the five versioned history REST routes, history contracts, structured errors, OpenAPI schemas, generated TypeScript types, shared fixtures and tests.

**Verification passed**
- Release builds with zero warnings
- 87 contract tests and 141 gateway tests
- All four .NET formatting checks
- npm lint, formatting, OpenAPI drift and 585 tests

**Known limitation:** The recorder does not expose every queued reference. Pending lookup uses recorder and live-state evidence, so older pending references following recording losses or rejected admissions may be reported as unknown.

No new projects or packages are needed. Changes remain uncommitted, with `Moav.slnx` and `Directory.Packages.props` untouched.