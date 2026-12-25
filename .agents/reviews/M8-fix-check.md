All 15 findings are fixed for the failure each one described. I judged this by reading the code and tests on `main`; I ran no tests or build.

Paths are relative to `apps/demo/`. "src" paths drop the `src/` prefix, and test names are shortened.

| ID | Status | Evidence | Test |
|---|---|---|---|
| H1 | FIXED (note 1) | Recorder starts at app start (`main.ts:25`, `stores/timeline.ts`). Live records its own recovery (`features/live/store.ts:408,449,618`). "No interruption yet" is gone and the covered period is stated (`features/sources/SourcesView.vue:81-87`). An outage with nothing subscribed says so (`stores/timeline.ts:118-124`). | `test/features/sources/store.test.ts:207,223`; `test/features/live/store.test.ts:483,503`; `e2e/findings.spec.ts:16` |
| M1 | FIXED | Live hands over `timeBasis: 'received'` (`features/live/store.ts`, in the investigate action), and History applies it (`features/history/store.ts:148`). | `test/features/history/store.test.ts:105`; `test/features/live/store.test.ts` (asserts the handed-over basis) |
| M2 | FIXED | Zoom restores the query that produced the buckets, and zoom back does too (`features/history/store.ts:276-300`). | `test/features/history/store.test.ts:113` |
| M3 | FIXED | A closed watch clears health and retries, as does a refused subscribe (`stores/session.ts:386-397,406-414`). | `test/stores/session.test.ts:196,214` |
| M4 | FIXED (note 2) | A request with no outcome is read every 2 s until it has one (`features/sources/store.ts:273-292`). | `test/features/sources/store.test.ts:232` |
| L1 | FIXED (note 3) | Skipped signal observations are counted (`features/live/store.ts:491-493`) and shown per stream (`features/live/UnitChart.vue:136-137`). | `test/features/live/store.test.ts:515` |
| L2 | FIXED | The counter resets once the discarded data leaves the window (`features/live/window.ts:156,202`). | `test/features/live/window.test.ts:81` |
| L3 | FIXED | The banner is closable (`features/live/LiveView.vue:66-74`) and clears on selection change (`features/live/store.ts:249,288,295`). The gap notice is timestamped and expires (`:528,684`). | `test/features/live/store.test.ts:531,544`; `test/components/states.test.ts:46` |
| L4 | FIXED | The range is computed from an anchor (`features/history/BucketChart.vue:23,79-80`). | `e2e/findings.spec.ts:82` (browser only) |
| L5 | FIXED | The opener is remembered and refocused on close (`features/history/ParentReport.vue:37-50,68`). | `e2e/findings.spec.ts:111` (browser only) |
| L6 | FIXED | Button names include source, entity, signal and time (`features/history/RawTable.vue:47`, `TransitionList.vue:44`, `model.ts:79`). | `e2e/findings.spec.ts:101` (browser only; covers raw rows, not transitions) |
| L7 | FIXED | The chart is a focusable slider with arrow, Home, End and Escape keys and spoken values (`features/live/UnitChart.vue:44,92-101`). | `test/features/live/chart.test.ts:46`; `e2e/findings.spec.ts:42` |
| L8 | FIXED | Each request shows its input and ID (`features/sources/SourceCard.vue:97`). | `test/features/sources/store.test.ts:246`; `e2e/findings.spec.ts:58` |
| L9 | FIXED (note 4) | Only the app banner remains (`App.vue:134`), using display names and card state labels (`shell/health.ts:31-34`). | `test/shell/health.test.ts:38`; `e2e/features/sources.spec.ts` (one-banner assertion) |
| L10 | FIXED | Giving up sets a card warning with Retry (`features/sources/store.ts:411,423`; `SourceCard.vue:54-62`). | `test/features/sources/store.test.ts:256` |

Remaining: none

**Smaller gaps outside the original failures**

1. **H1:** if you leave Live or Sources after reconnecting but before the streams finish recovering, the timeline records neither the recovery nor a "not checked" entry (`features/live/store.ts:789`). The coverage caption only partly warns of this.
2. **M4:** a page stop, such as going into the back/forward cache, cancels the follow-up reads (`features/sources/store.ts:502`). On restart only requests with an error are read again (`:495`). A request that was still `running` would then stay that way with no "Check status" button. I inferred this from the code and did not reproduce it. Changing `:495` to revalidate every open request should close it.
3. **L1:** late or duplicate *reports* are still dropped without a count (`features/live/store.ts:509`). The finding was about observations missing from the chart.
4. **L9:** `degradedMessage` (`features/sources/model.ts:67`) is no longer used anywhere, and its test was removed, so it can be deleted.
