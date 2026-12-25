APPROVED

## Summary of Changes & Verification
- **Application & UI Features**: Implemented the complete History workspace (`apps/demo/src/features/history/`) including `QueryForm`, `BucketChart` (with empty bucket hashing and range selection/zoom), `RawTable` (with bounded rows and load-more paging), `TransitionList`, `ParentReport` (with revision notes and schema/payload inspection), `CoverageSummary`, `ExportPanel`, and `FailureState`.
- **Model & Store Logic**: Implemented robust query builder (`buildQuery`, `buildExportRequest`), interval validation, row sorting (`byTime`), transition mapping, bucket domain calculation and plotting, coverage warnings (`coverageWarnings`), and comprehensive error classification (`classifyFailure`).
- **Export & Verification**: Implemented chunk collection via `collectExport` ensuring files are saved only after successful iterator completion (`STO-02`), with progress tracking and cancellation support.
- **Testing**: Added extensive unit tests (`model.test.ts`, `store.test.ts`) and Playwright E2E test (`history.spec.ts`) covering raw observation paging, numeric buckets, state transitions, parent report drill-down, coverage warnings, flag filtering, and export handling.
- **Shared Files**: `Moav.slnx` and `Directory.Packages.props` were left untouched.
