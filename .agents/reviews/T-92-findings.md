APPROVED

### Summary of T-92 Review

- **APP-01 (Discovery Tree & Search):** Fully implemented in `DiscoveryTree.vue`, `DiscoveryNode.vue`, and `tree.ts`, building a searchable hierarchy of sources, entities, reports (with nested `categoryPath`), and signals directly from catalog descriptors.
- **Multi-Stream Selection & Charting:** Users can select up to 20 numeric streams and 10 reports. Refusal message correctly shown for 21st stream. Plain SVG charts (`UnitChart.vue`, `chart.ts`) group series by unit without mixing disparate units on one axis. Comprehensive telemetry table (`StreamTable.vue`) displays unit, validity, availability, freshness, timestamps, and delivery mode.
- **Application-Owned Live Window:** Bounded to 5 minutes, 20,000 observations per stream, and 200,000 total in `window.ts`, with truncation metrics disclosed. Covered by Vitest tests in `window.test.ts`. Throttled rendering at 4 Hz (`PUBLISH_INTERVAL_MS = 250`).
- **Subscriptions & Recovery (SUB-01, REC-01):** Manages initial snapshots, live batches, gaps (rendered as non-interpolated breaks), interrupted/recovering states, and historical backfill recovery. Report panels (`ReportPanel.vue`) inspect latest JSON payloads.
- **Lifecycle & Persistence (Workflow 6):** Subscriptions release correctly upon removal or workspace deactivation. Selections are scoped by deployment, adapter, and source, revalidated against catalogs, and stale entries dropped with notices.
- **History Integration:** 'Investigate in history' correctly wires selected streams and intervals to `stores/investigation.ts`.
- **E2E Testing:** Playwright tests (`live.spec.ts`) verify multi-stream subscription, report subscription, values advancing, connection recovery, viewport handling, and empty/loading/catalog-error states.
- **Project Structure:** `Moav.slnx` and `Directory.Packages.props` were left untouched.

### Notes (non-blocking)
- All new files compile cleanly, pass existing and new Vitest/Playwright suites, and adhere strictly to architecture and M8 roadmap guidelines.
