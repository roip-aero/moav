T-93 is implemented: there is a new History workspace in `apps/demo`, and nothing is committed. There was no T-93 findings file, so there were no earlier blockers to fix.

**Acceptance criteria**

| Criterion | What works | Checked by |
|---|---|---|
| APP-01, HIS-01: query and paging | Stream picker across all sources and entities, `[from,to)` prefilled from the investigation store, receipt or source time, quality policy. Raw results come 200 per page with "Load more", up to 2,000 rows. | Vitest; browser for picking streams and running a query |
| HIS-02: buckets, transitions, zoom | One chart per stream with min, max and average; streams with the same unit share a scale, and empty buckets are hatched. Boolean and enum changes show the previous value. Selecting a bucket range re-queries raw data, with a way back. | Buckets and zoom in the browser; transitions in Vitest only |
| HIS-02: parent report | Shows provider, catalog and schema revision, source and receipt time, flags, payload and schema, with a note when the revision is older. | Browser; the older-revision note is untested |
| COV-01: coverage and flags | Coverage appears with each result. Partial or unknown coverage, gaps and retention removal have separate warnings. Duplicate, late and no-source-time flags can be shown, isolated or hidden, and are labelled in text. | Warnings and filter queries in Vitest |
| STO-02: export | ZIP or CSV (CSV is disabled for array or object streams), with a byte count and Cancel. A file is saved only after the transfer completes. | Vitest for success, failure and cancel; ZIP download in the browser |
| States | History disabled or unavailable, no results, loading and query limits each show a next step. | Error classification in Vitest; not seen in the browser |
| Playwright, `Provider=Demo` | Compares two sources, zooms to raw, opens a parent report and downloads an export whose manifest contains coverage. | Passes |

**Verification**
- `npm test`: demo 150 passed; client 708 passed, 1 skipped.
- `npm run test:e2e --workspace @moav/demo`: 8 of 8 passed. The only later change was a formatting fix to the history spec.
- `npm run lint` and `npm run format:check`: clean.
- **.NET checks:** I added no .NET code or projects, so there was nothing of mine to run `dotnet build`, `test` or `format` on.

**Files**, all within the ones assigned:
- `apps/demo/src/features/history/`
- `apps/demo/test/features/history/`
- `apps/demo/e2e/features/history.spec.ts`

No changes are needed to `Moav.slnx` or `Directory.Packages.props`.

**Worth knowing**
- I wrote the tests together with the code, so I did not see them fail first.
- "Coverage unknown" appears when the interval starts before recording began, or ends where the recorder has not caught up. That is what the gateway reports.
- An export is held in the browser until it is verified, so very large ones depend on browser memory.
- State transitions have no "Load more", because the gateway gives no cursor for them. Above 2,000 results it asks you to narrow the interval.
