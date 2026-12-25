# M8 demo UI gate review

I reviewed `git diff e87bee7 HEAD -- apps/demo/src` by reading the code, SDK, gateway, specs and screenshots. I ran no build, tests or browser and reproduced no scenario, so the failures below follow from the code. Where a committed screenshot also shows the problem, I say so. No files were edited.

## Critical

None found.

## High

### H1. The connection timeline can say "No interruption yet" after an interruption, and omits recovery outside Sources

- **Where:**
  - `apps/demo/src/features/sources/store.ts:111`: `export const useSourcesStore = defineStore('sources', () => {`
  - `apps/demo/src/features/sources/store.ts:496`, in `deactivate()`: `await releaseAll();`
  - `apps/demo/src/features/sources/SourcesView.vue:85`: `title="No interruption yet"`
- **Cause:** Only components in `features/sources` instantiate this store. Its connection watcher (`:499`) and source-state watcher (`:514`) therefore don't exist until Sources is first opened. Leaving Sources also releases its subscriptions, and the revalidation, backfill and gap entries come only from those.
- **Failure:**
  - Open the app on Live, drop and restore the connection, then open Sources for the first time. The timeline states "No interruption yet".
  - If Sources was opened earlier but is not active during the outage, only disconnect and reconnect are recorded. `w5-recovery-timeline.png` shows this: the 08:59:00–08:59:09 outage has no revalidation, backfill or gap entry, while the 08:59:12 one does.
  - This is the evidence workflow 5 and REL-01 rely on.
- **Fix:** Start the recorder with the session at app start-up, and record recovery from the active workspace's subscriptions too. At minimum, state the period covered ("Recorded since Sources was opened at …") and stop claiming there was no interruption.

## Medium

### M1. Live passes a receipt-time interval to History, which may query it as source time

- **Where:** `apps/demo/src/features/history/store.ts:142-143`:
  ```ts
  form.from = appliedInterval.from;
  form.to = appliedInterval.to;
  ```
  The Live interval is defined at `features/live/store.ts:101`: `/** The visible interval, in gateway receipt time. */`. `applyContext()` never sets `form.timeBasis`.
- **Failure:** The user chose "Source time" in History earlier, then uses "Investigate in history" from Live. The receipt interval is queried on source time. After an accelerated run the two differ by minutes (`w7-live-during-burst.png`: source 09:03:46, receipt 08:59:18), so the result is empty or covers the wrong period.
- **Fix:** Carry the time basis in the investigation context, or set `form.timeBasis = 'received'` when taking over a Live interval.

### M2. Zoom uses the edited form, not the query that produced the buckets

- **Where:** `apps/demo/src/features/history/store.ts:268-272`:
  ```ts
  form.from = from;
  form.to = to;
  form.mode = 'raw';
  zoomedFrom.value = before;
  await run();
  ```
  `run()` then reads the form at `:212`: `const wanted = criteria();`
- **Failure:** Buckets for streams A and B are shown on receipt time. The user changes the streams, time basis or quality filter without running the query, then selects a bucket and zooms. The raw rows belong to a different query than the bucket they were opened from.
- **Fix:** Before zooming, restore streams, time basis, quality and flags from `result.query`.

### M3. App-bar health can freeze at an old value while connected

- **Where:** `apps/demo/src/stores/session.ts:366-368`:
  ```ts
  const alive = healthWatch && healthWatch.state !== 'closed' && healthWatch.state !== 'faulted';
  if (healthOwner === owner && (healthPending || alive)) {
    return;
  ```
  The value is hidden only while disconnected (`:103`): `const health = computed(() => (connectionState.value === 'connected' ? reportedHealth.value : null));`
- **Failure:** After an automatic reconnect, the SDK re-registers the health subscription. If that fails, the watch faults after `watchHealth` has already seen it as alive, and nothing observes the closure. The chip keeps showing the pre-outage "healthy · 3/3 sources" even if a source is now interrupted. A failed `subscribeHealth` is likewise not retried until the next connection (`:384`).
- **Fix:** Observe the watch's `closed` promise, clear `reportedHealth`, and resubscribe with a delay while connected. Retry a failed subscribe the same way.

### M4. A control request still running after reconnect is never followed to its outcome

- **Where:**
  - `apps/demo/src/features/sources/store.ts:313`: `settle(entry.id, detail);`
  - `apps/demo/src/features/sources/store.ts:545`: `if (entry.open && entry.error) void revalidate(entry);`
  - `apps/demo/src/features/sources/SourceCard.vue:79`: `v-if="request.open && request.error"`
- **Failure:** The connection drops while a control request is pending, so it shows "Outcome unknown". On reconnect, a single read returns `running`. `settle` clears the error and leaves the request open. No polling follows, the "Check status" button disappears, and later reconnects skip the entry. It shows "running" indefinitely, although workflow 5 requires authoritative request state.
- **Fix:** In `revalidate`, keep polling until there is an outcome, or offer "Check status" for every open request that is not being followed.

## Low

### L1. Live drops duplicate and late observations without saying so

- **Where:** `apps/demo/src/features/live/store.ts:457`: `if (observation.flags.includes('duplicate') || observation.flags.includes('outOfOrder')) {`
- **Failure:** In the `late` or `duplicate` scenario these observations are missing from the chart with no count or explanation. The caption says only "A break in a line is a gap. Nothing is interpolated." (`LiveView.vue:133`).
- **Fix:** Count them per stream and show "n late or duplicate observations not drawn; see History".

### L2. The truncation warning outlives the truncated data

- **Where:** `apps/demo/src/features/live/window.ts:180`: `series.truncated++;`
- **Failure:** The counter resets only when a series is removed or cleared. After one burst, `v-if="store.data.truncated"` (`LiveView.vue:100`) keeps warning that some lines start late, even once the affected period has left the window.
- **Fix:** Store the time of the newest discarded observation and clear the warning when it falls out of the window.

### L3. Live notices never go away

- **Where:**
  - `apps/demo/src/features/live/LiveView.vue:66`: `<v-alert v-if="store.notice" type="info" class="mb-4" data-testid="selection-notice">{{ store.notice }}</v-alert>`
  - `apps/demo/src/features/live/store.ts:491`: ``runtime.notice = `Delivery gap (${error.gap.lost} observations lost), resubscribed`;``
- **Failure:** The "Removed from the selection…" banner has no close button and is never cleared. A stream's gap notice also stays after successful recovery and is cleared only by a further failure, so an old problem looks current.
- **Fix:** Make the banner closable and clear it on the next selection change. Timestamp or expire the gap notice.

### L4. A bucket range can grow but not shrink

- **Where:** `apps/demo/src/features/history/BucketChart.vue:80`: `? { start: Math.min(current.start, index), end: Math.max(current.end, index) }`
- **Failure:** After extending one bucket too far, Shift+Arrow back or Shift+click inside the range does nothing. The user must start the selection again.
- **Fix:** Keep an anchor index and compute the range from the anchor to the current index.

### L5. Closing the original report loses keyboard focus

- **Where:** `apps/demo/src/features/history/ParentReport.vue:42`: `<v-btn size="x-small" aria-label="Close the original report" @click="store.closeParent()">Close</v-btn>`
- **Failure:** Closing removes the focused button and nothing restores focus. A keyboard user loses their place in a long result table.
- **Fix:** Remember the button that opened the report and focus it on close.

### L6. Every row's "open report" button has the same accessible name

- **Where:** `apps/demo/src/features/history/RawTable.vue:47` and `TransitionList.vue:43`: `aria-label="Open the original report"`
- **Failure:** A screen reader's button list shows many identical entries.
- **Fix:** Include the stream and time in the label.

### L7. Past values in the Live chart are available only by pointer

- **Where:** `apps/demo/src/features/live/UnitChart.vue:73`: `@pointermove="onMove($event.clientX, $event.currentTarget)"`
- **Failure:** Keyboard and screen-reader users can't read any earlier value. The chart's label refers them to a table that holds only current values, while T-96 asks for a text or table equivalent.
- **Fix:** Add a keyboard cursor, or a text summary per series (minimum, maximum, latest).

### L8. Entries under "Latest requests" can't be told apart

- **Where:** `apps/demo/src/features/sources/SourceCard.vue:76-77`:
  ```html
  {{ actionOf(request.kind) }}
  <strong data-testid="request-status">{{ request.status }}</strong>
  ```
- **Failure:** `w3-sources-diagnostics.png` shows four identical "Run scenario succeeded" rows. The audience can't see which scenario each one ran.
- **Fix:** Show the scenario or input, and the request ID.

### L9. Sources shows two differently worded banners for one problem

- **Where:**
  - `apps/demo/src/App.vue:134`: `<DegradedBanner v-if="banner" :message="banner" class="mb-4" data-testid="degraded-banner" />`
  - `apps/demo/src/features/sources/SourcesView.vue:57`: `<DegradedBanner v-if="store.banner" :message="store.banner" class="mb-4" data-testid="sources-banner" />`
- **Failure:** `w5-source-interrupted.png` shows "demo.uav-b (reconnecting)" and "Synthetic UAV B (interrupted)" together. It reads as two faults, and one uses a raw provider ID.
- **Fix:** Use display names and one state vocabulary, and show only one banner on Sources.

### L10. A source can stop being watched with no warning on its card

- **Where:**
  - `apps/demo/src/features/sources/store.ts:360`: `if (!probe.handle && !probe.abort && probe.failures <= RESUBSCRIBE_LIMIT) {`
  - `apps/demo/src/features/sources/store.ts:430`, in the closed path: `probe.failures++;`
- **Failure:** If the subscription closes repeatedly without delivering a live batch, retries stop at the limit. This path never sets `watchErrors`, so "Last observation" freezes. The only trace is the gap entries in the timeline.
- **Fix:** Set `watchErrors` when the limit is reached and offer a retry.

## Unconfirmed observation

Every History screenshot shows "Coverage unknown". That includes the zoomed query in `w2-history-raw-report.png`, whose interval lies entirely within the retained range. The gateway returns this status when the recorder is uncertain about the interval or the store reports neither complete nor partial coverage. I didn't establish which applies, so I'm not counting it as a UI defect. Check it before a live demo, because it undermines the History story.

**M8 UI verdict: NOT READY** — the connection timeline can state "No interruption yet" after a real interruption and omits recovery that happens outside Sources (H1), which breaks the evidence for workflow 5 and REL-01.
