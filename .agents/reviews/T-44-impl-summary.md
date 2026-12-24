Implemented T-44 in the working tree, without committing.

- Added immutable report subscription, snapshot, batch, acknowledgement and replacement contracts with versioned JSON fixtures.
- Extended `LiveState` with independent report routing, atomic replacement, revision tracking and explicit discarded-delivery counts.
- Added delivery-mode, quality-policy, snapshot-race, overflow and registration-cleanup tests.

**Verification passed**

| Check | Result |
|---|---|
| Release builds | 4 projects, zero warnings |
| Contract tests | 88 passed |
| Application tests | 356 passed |
| Format verification | All 4 projects passed |

No new projects or packages are required. `Moav.slnx` and `Directory.Packages.props` remain untouched. No npm work was involved.