Implemented T-36 across four new files in the authorized directories. Reused the existing indexed raw readers and added revision-aware parent resolution, fixed-boundary checkpoint recovery, and 14 regression tests covering query parity, cancellation, indexes, and WAL concurrency.

**Verification passed**
- Release builds for all three projects, zero warnings or errors.
- All 320 application tests passed.
- Formatting checks passed for all three projects.

No new projects or packages are needed. Shared files remain untouched, and changes are uncommitted.