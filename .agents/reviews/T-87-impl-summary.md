Implemented T-87 across 16 files, including the catalog fixture, ingestion diagnostics, Gateway readiness, provider conformance, simulation step limits, and regression tests.

**Readiness now follows the specification.** Unavailable optional databases return HTTP 200 with `Degraded` status and reasons in health responses and logs. Live functionality remains available, while dependent APIs preserve `HISTORY_UNAVAILABLE` and `LEDGER_UNAVAILABLE`.

**Verification passed**
- Gateway tests three consecutive times, each with 313 passed and 2 expected skips.
- All four other affected .NET test suites passed three times.
- Release builds completed with zero warnings.
- .NET formatting, npm lint, formatting, and tests passed.

All four previously reported Gateway failures are resolved. Changes remain uncommitted. `Moav.slnx` and `Directory.Packages.props` are untouched.