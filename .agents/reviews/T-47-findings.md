APPROVED

### Review Summary

Task T-47 has been implemented cleanly and comprehensively, adhering strictly to architectural requirements, ADRs, and specifications (`history.md`, `api.md`, `operations.md`).

#### Key Findings
- **API & Endpoints:** `POST /api/v1/history/export` correctly handles both scalar CSV (`text/csv`) and self-contained ZIP (`application/zip`) formats, utilizing validated history selections, clock parameters, quality policies, flag filters, and a fixed committed boundary.
- **Validation & Safety:** Structured signals (Arrays/Objects) are rejected prior to CSV streaming. Concurrency is correctly capped at 2 active exports per gateway using `SemaphoreSlim` with HTTP 429 (`HISTORY_EXPORT_LIMIT`) and `Retry-After`.
- **Retention & Integrity:** Retention generation checks (`CheckAsync`) protect multi-page exports from mid-flight retention truncation. Bounded page reads (`PageSize = 256`) and streaming pipeline integration (`HistoryExportStream`) prevent unbounded buffering.
- **Export Bundles (`ZIP`):** Generates robust, self-contained archives including `manifest.json`, `catalog.json`, `schemas/`, `reports.ndjson`, and `signals.ndjson`, preserving exact revisions, original schemas, parent contexts, and coverage metadata.
- **OpenAPI & Client:** OpenAPI definitions and generated client types (`packages/client/src/generated/rest.ts`, `WireSchema.cs`) are fully updated. Neither `Moav.slnx` nor `Directory.Packages.props` were modified.
- **Testing:** Comprehensive test suites (`ExportTests.cs`, `StreamingTests.cs`) thoroughly validate CSV parsing, exact row comparison, escaped text/decimals, ZIP structure validation, blocked destination backpressure, cancellation, and concurrency limits.
