Implemented all five T-87 fixes across 15 files, with regression tests. Changes remain uncommitted. `Moav.slnx` and `Directory.Packages.props` are untouched.

**Verification**

- Release builds passed with zero warnings.
- .NET formatting, ESLint, and Prettier passed.
- Application, conformance, simulation, and synthetic provider tests passed three times.
- npm tests passed three times.

**Remaining blocker:** All three Gateway runs had 309 passed, 2 skipped, and 3 failed. Three existing tests outside my authorized paths still expect HTTP 200 when storage initialization fails. The corrected readiness endpoint returns 503.

I need permission to update those three tests to complete the gate.