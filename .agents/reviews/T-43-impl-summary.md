Implemented T-43 and left all changes uncommitted in the working tree.

- Added flag filters, opaque cursors, stable pagination boundaries, and distinct cursor errors.
- Updated SQLite and in-memory readers, gateway endpoints, regression tests, and generated TypeScript REST types.
- Enforced the shared 16-query ceiling with cancellation-safe permit release.

**Verification passed:** Release builds with zero warnings, all 607 .NET tests, project formatting checks, npm lint, format checks, and tests.

Cursors expire after 15 minutes and become invalid on gateway restart. No new projects or packages are required. `Moav.slnx` and `Directory.Packages.props` remain untouched.