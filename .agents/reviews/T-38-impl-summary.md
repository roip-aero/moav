Implemented T-38 and left all changes uncommitted.

- Restored compatible SQLite state before ingestion, preserving timestamps, observation references, freshness, and historical provenance.
- Integrated recording, retention, configuration validation, degraded health, and shutdown flushing into the gateway lifecycle.
- Regenerated TypeScript REST types and added restart, compatibility, and storage-failure tests.

**Verification passed:** 844 .NET tests, 584 npm tests, Release builds with zero warnings, .NET formatting, ESLint, and Prettier.

History defaults to disabled. Set `History:Enabled` to `true` to enable persistence.

No new projects or NuGet packages are needed. The gateway references the existing SQLite project. `Moav.slnx` and `Directory.Packages.props` remain untouched.