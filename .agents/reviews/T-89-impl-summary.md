Implemented all five T-89 findings with regression tests.

- Fixed BFF coverage persistence, recovered freshness, and incompatible-gateway retries.
- Protected unrelated package artifacts using verified staging.
- Added M6 CI checks for packaging, isolation failures, Chromium, Node 20/24, and the BFF.

**Verification passed**
- Release builds with zero warnings.
- All 67 BFF tests passed three consecutive runs.
- npm tests passed three runs, with one existing skipped test.
- .NET formatting, ESLint, Prettier, packaging, and all M6 smoke suites passed.

Changes remain uncommitted. `Moav.slnx` and `Directory.Packages.props` are untouched. M6 exit evidence remains assigned to T-74.