Implemented T-88 and fixed all five findings with deterministic regression tests.

- **C# and TypeScript SDKs** reject unverified catalog revisions, including `LastValid`.
- **TypeScript** enforces schema formats and signal validity, preserves cache ordering, and releases stale entries on handle disposal.
- Added shared synthetic validation fixtures and updated SDK documentation.

**Verification passed three consecutive times**

| Suite | Result per run |
|---|---:|
| C# Client | 406 passed |
| C# Domain | 107 passed |
| TypeScript Client | 694 passed, 1 conditional skip |
| Demo | 59 passed |

Release builds completed with zero warnings. .NET formatting, ESLint, and Prettier passed. One earlier request-parity failure passed in isolation and on all three subsequent runs.

Changes remain uncommitted. `Moav.slnx` and `Directory.Packages.props` are untouched.