All 15 findings in T-108 (H1, M1–M4, L1–L10) are fixed, and the final checks pass. Nothing is committed.

**Every finding fixed, with a regression test**

| Finding | What changed |
|---|---|
| H1 | The timeline now records from app start, and Live's subscription recovery is recorded as well as Sources'. It shows when recording started and no longer says "No interruption yet". |
| M1 | Live hands History a receipt-time interval, and History switches to that time basis. |
| M2 | Zoom and Back use the query that produced the buckets, not later form edits. |
| M3 | If the health watch ends or is refused while connected, the old value is cleared and it subscribes again. |
| M4 | A request still running after reconnect is polled until it has an outcome. |
| L1–L3 | Late and duplicate observations are counted on the chart. The truncation and delivery-gap warnings expire. The removal banner can be closed. |
| L4–L6 | Bucket ranges can shrink, closing a report returns focus, and each "Open" button has its own name. |
| L7 | Live charts have a keyboard cursor (arrows, Home, End, Escape). |
| L8, L10 | Requests show their input and ID. A source that stops being watched shows a warning with Retry. |
| L9 | There is now one banner, using display names and the same states as the cards. |

**Where "fails before the fix" is only partly shown**
- **Seen failing on the old code:** the tests for M1, M2, M3, L2–L7 and L9.
- **Not seen failing on their own assertions:** the tests for H1, M4, L1, L8 and L10. Before the fix, their test files failed to load because the new timeline module didn't exist.

**One limit on H1:** backfills are recorded only while Live or Sources is open. An outage seen from History or Operations still logs the disconnect and reconnect, and says missed observations were not checked. The timeline states this limit. I didn't add permanent background subscriptions, because workflow 1 checks that every subscription is released.

**Design and screenshots**
- The T-96 design is kept. The visible additions are the request detail line, the timeline coverage note, the late/duplicate count and the Retry button.
- I couldn't set `MOAV_SCREENSHOTS=1` in this session, so I copied the pictures from the suite's `test-results/` output and inspected the changed Sources ones.
- `w7-live-during-burst.png` and the three `w6-standalone-*.png` files were also replaced but differ only in data and timestamps. `git restore` needed an approval I couldn't get, so you may want to revert those four.

**Checks**
- `npm run lint` and `npm run format:check` are clean.
- `npm test` passes: 268 demo tests, and 712 client tests with 1 skipped.
- The demo type check and build pass.
- The browser suite passes 30 of 30, including the accessibility checks in both themes.
- I changed no .NET code, so I didn't run `dotnet format` or `dotnet test`.

**Files changed**
- **Source (`apps/demo/src`):** one new file, `stores/timeline.ts`, plus edits to the Live, History and Sources features, the session and investigation stores, the health summary, `App.vue` and `main.ts`.
- **Tests:** new regression tests in `apps/demo/test`, and a new `apps/demo/e2e/findings.spec.ts`.
- **Existing tests updated for intended changes:** workflow 5 now expects 6 backfill entries instead of 3, the Sources banner checks point at the app banner, the chart is now a `slider` rather than an `img`, and the health wording is new. I removed the test for the deleted second banner.

The review also noted, without confirming it as a defect, that every History screenshot shows "Coverage unknown". I didn't investigate it; check it before a live demo.
