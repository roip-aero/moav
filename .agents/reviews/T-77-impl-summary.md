Implemented **T-77** across 14 files, addressing all seven findings.

- Bounded watch cleanup retries in both SDKs.
- Fixed TypeScript retention, async callback handling, and filter normalization.
- Strengthened terminal validation with shared malformed-response fixtures.
- Added provider invocation counters to both replay integration tests.

**Verification passed three consecutive times.**

| Check | Result per run |
|---|---|
| .NET tests | 583 passed, 3 skipped |
| npm tests | 634 passed, 1 skipped |
| Release builds | 0 warnings, 0 errors |
| Formatting and lint | Passed |

The npm workspace runner emitted an existing Node `DEP0190` deprecation warning outside the owned files.

Changes remain uncommitted. `Moav.slnx` and `Directory.Packages.props` are untouched.