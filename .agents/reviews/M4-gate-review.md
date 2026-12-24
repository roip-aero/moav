## Critical

### C1. Numeric aggregation can exhaust gateway memory

**Location:** `src/Moav.Application/History/Queries/NumericAccumulator.cs:85–95,115–118`

A floating-point observation with an extremely small exponent can pass finite-number validation. The accumulator then reparses its original decimal representation and expands the exponent into a potentially million-digit average. A query covering thousands of such buckets can exhaust memory before serialization. The expensive `BigInteger` operations also lack cancellation checks.

This violates T-45's bounded scan and cancellation requirements.

**Minimal fix:** Bound the supported precision and scale for aggregation, normalize floating-point inputs according to their declared type, and reject excessive precision explicitly. Preserve exact integer and decimal representations. Add extreme-exponent and cancellation tests.

## High

### H1. Real gateway coverage prevents ordinary reconnect backfill

**Location:** `src/Moav.Gateway/Runtime/HistoryRuntime.cs:103–111`, `src/Moav.Infrastructure.Sqlite/Writing/Recording.cs:115–117`, `packages/client/src/recovery.ts:35–40`, `src/Moav.Client/Internal/Backfill.cs:139–148`

The gateway advances durable continuity evidence once a minute. Both SDKs request coverage ending at the current reconnect time. Between checkpoints, SQLite reports that interval as unknown, even when the recorder is healthy and all relevant observations have committed.

TypeScript immediately abandons backfill and requests a snapshot. C# marks recovery incomplete. The mocked recovery tests supply complete coverage directly, concealing this integration failure.

**Minimal fix:** Establish a safe recorder checkpoint for the requested recovery boundary before evaluating coverage, or wait for sufficient positive evidence within a bounded deadline. Test reconnect against the actual SQLite recorder between maintenance ticks.

### H2. C# reconnect can permanently discard unread observations

**Location:** `src/Moav.Client/Internal/Selection.cs:76–77,105–108`, `src/Moav.Client/Internal/Backfill.cs:57–69,82–107`

A historical-backfill subscriber receives a batch but has not consumed it when the connection drops. `ResetRevision` drains the unread channel during restoration. The batch identities remain in `seen`, so historical replay suppresses those same observations as duplicates.

The discarded entries increment `DiscardedEvents`, while recovery completeness checks use `DroppedBatches`. Recovery can consequently report success even though the application never received the observations.

**Minimal fix:** Preserve unread batches across reconnect, or remove their deduplication identities before replay and explicitly account for any unrecoverable loss. Test interruption with an unread batch followed by overlapping history.

### H3. TypeScript rejects valid predecessor-only history pages

**Location:** `packages/client/src/history-validation.ts:176,217`

With `includePrevious: true`, `limit: 1`, a predecessor and an in-range observation, the gateway correctly returns the predecessor alone with `hasMore: true`.

The SDK validates `previous` without incrementing `size`, then rejects the page because `hasMore` requires `size > 0`. The same error prevents full traversal of multi-stream queries whose first pages contain only predecessors.

The validator also permits responses exceeding the global limit when predecessors are present.

**Minimal fix:** Count each returned predecessor against `size`. Add signal and report traversal tests with limits of one and two and multiple predecessors.

### H4. TypeScript backfill follows a moving boundary indefinitely

**Location:** `packages/client/src/recovery.ts:34–69`

Each recovery iteration obtains a new committed position. Completion requires another availability read to return exactly the same position and zero recording lag.

With continuous writes, particularly unrelated streams committing between requests, that condition may never be satisfied. A healthy gateway can therefore cause recovery timeout, snapshot fallback or overlap-buffer overflow.

This defeats the fixed-boundary requirement in T-49 and `history.md` §Coverage and recovery.

**Minimal fix:** Pin the initial recovery boundary, perform a bounded persistence-lag reconciliation through a second fixed boundary, then hand over to buffered live delivery. Test with continuous unrelated commits.

### H5. TypeScript silently advances past unrecovered historical occurrences

**Location:** `packages/client/src/recovery.ts:12–14,33,47–53`

The duration check measures the interruption length. Individual historical occurrences older than the configured window are silently skipped, but the checkpoint advances past them.

For example, an application supplies an old persisted checkpoint and experiences a short disconnect. Selected observations between that checkpoint and the duration cutoff are never delivered. Recovery can still finish without an error. C# explicitly reports this condition as incomplete.

**Minimal fix:** Detect occurrences excluded by the recovery window and surface incomplete recovery before advancing beyond unprocessed data. Cover an old checkpoint combined with a short interruption in both SDKs.

### H6. A rejected TypeScript replacement can leave a dead subscription marked live

**Location:** `packages/client/src/subscription.ts:833–841`, `packages/client/src/client.ts:1055–1066`

A queue-overflow `DeliveryGap` closes the existing gateway registration while an update is outstanding. `#applyGap` returns early because `replacing` is set. The gateway subsequently rejects the update because the registration has closed.

The update cleanup clears `replacing` without applying the deferred closure. The handle remains live indefinitely and receives no further data.

**Minimal fix:** Retain the closing gap until the update settles. If the original revision remains current, terminate the handle with that gap. Test both structured rejection and invocation failure.

### H7. Gateway replacement can revive a sealed subscription without reinitializing it

**Location:** `src/Moav.Gateway/Hubs/SubscriptionDispatcher.cs:450–453,511–522`, `src/Moav.Application/Live/LiveState.cs:328–354,420–450`

After overflow, the dispatcher seals the queue and awaits delivery of the closing gap. The registration remains eligible for replacement during that wait.

If an update retains an existing stream, observations committed after sealing are ignored. The replacement treats that stream as retained and omits it from its snapshot. Those observations are absent from both the recorded loss count and the replacement snapshot.

**Minimal fix:** Atomically mark the registration as closing before sealing it. Reject replacements of closing registrations and require fresh initialization. Exercise both signal and report updates with the closing gap send blocked.

### H8. TypeScript can deliver obsolete buffered revisions after replacement

**Location:** `packages/client/src/subscription.ts:342–355,557–563,1038`

Queue a revision-one observation for stream A without attaching a consumer. Replace the selection with stream B, complete the revision-two snapshot, then start iteration.

`#reset` clears pending snapshot delivery but retains the iterator backlog and callback outbox. The consumer can receive A after the replacement has taken effect. This violates the obsolete-revision rule and differs from C# replacement behavior.

**Minimal fix:** Remove obsolete entries from every delivery backlog when accepting a replacement, or validate their identity immediately before publication. Account for discarded entries explicitly.

### H9. C# deduplication can replay previously delivered observations after a busy interval

**Location:** `src/Moav.Client/Internal/Backfill.cs:14–15,57–77,126–133`

C# retains at most `max(1024, Recovery.BufferCapacity)` recent identities outside a scan. Its recovery checkpoint is captured at subscription or the preceding recovery and does not advance with ordinary live consumption.

A subscriber receiving more than 1,024 observations within its recovery duration can therefore evict already-delivered identities before disconnecting. Backfill starts from the old checkpoint and republishes those evicted observations.

**Minimal fix:** Track a safe processed checkpoint alongside bounded overlap identities. If the retained deduplication window becomes insufficient, explicitly report incomplete recovery instead of replaying evicted identities as new observations.

### H10. C# report recovery can report success despite missing batches

**Location:** `src/Moav.Client/Internal/Selection.cs:180–185`, `src/Moav.Client/Internal/SignalSubscription.cs:672–675`

The report batch handler increments `discontinuities` when a sequence is missing but does not call `NoteLoss()`. The signal handler does both.

If report batches 1 and 3 arrive during historical recovery, the handle can finish with `LastRecovery.Complete == true` despite detected delivery loss.

**Minimal fix:** Call `NoteLoss()` for report discontinuities and share the sequence-checking implementation between both handlers. Test a missing report batch during recovery.

### H11. The mandatory integrated M4 exit evidence is missing

**Location:** `.agents/TASKS.json:2211–2250`, `docs/implementation/requirements.md` rows HIS-01, HIS-02, SUB-01, REC-01 and COV-01

T-50 remains pending. The specified cross-SDK parity runner, integrated SQLite restart scenarios, measured exit evidence and `docs/implementation/m4-evidence.md` are absent.

Separate passing SDK tests cannot establish ADR-010 behavioral parity. In particular, mocked availability and recovery responses conceal the real recorder behavior described in H1, while existing pagination tests miss H3.

**Minimal fix:** Complete T-50 against an isolated real gateway and SQLite dataset. Compare normalized results, delivery identities, recovery outcomes and cleanup across both SDKs. Record actual suite counts and update the evidence matrix only after the integrated checks pass.

## Medium

### M1. TypeScript accepts incomplete snapshots as authoritative

**Location:** `packages/client/src/subscription.ts:737–759,804–817`, `packages/client/test/recovery.test.ts:105–115,201–210`

The SDK validates individual snapshot states but never verifies that every expected stream was supplied before `SnapshotComplete`.

The reset test illustrates the defect. It emits `SnapshotComplete` without any state for the selected stream and expects the replacement-lineage checkpoint to advance. An incomplete snapshot can therefore establish a new authoritative baseline while silently omitting current state.

**Minimal fix:** Track the expected snapshot keys, including only additions for replacements. Require an exact match before resolving the snapshot or installing its checkpoint. Correct the reset test to supply the expected state.

### M2. TypeScript misses an initial batch-sequence discontinuity

**Location:** `packages/client/src/subscription.ts:344,1154–1164`

The first received batch establishes `#lastSequence` without checking that it starts at one. If batches 1 and 2 are lost and batch 3 arrives first, the SDK reports zero discontinuities. Historical recovery can also overlook this loss.

C# initializes its sequence counter to zero and detects the same case.

**Minimal fix:** Initialize the expected sequence to one for every accepted generation and revision. Test a first batch numbered three separately from nonconsecutive global ingestion sequences.

### M3. Pagination metadata can describe data beyond the pinned boundary

**Location:** `src/Moav.Gateway/Api/RawHistoryEndpoints.cs:92–120`

Continuation requests recompute availability and coverage using the latest database state, then replace only `CommittedPosition` with the original cursor boundary.

A later commit can extend the available interval or alter coverage while remaining excluded from the returned observations. Consumers receive metadata combining two different database states.

**Minimal fix:** Preserve boundary-consistent metadata throughout traversal, or expose current recorder metadata separately from the pinned query metadata. Assert metadata consistency during concurrent late writes.

### M4. Unrelated retention invalidates long-running exports

**Location:** `src/Moav.Application/History/Export/HistoryExport.cs:19–25,33–35,96`

The export compares a database-wide retention generation after every page and again after writing the final CSV row.

An export of the newest five minutes can fail when the minute maintenance sweep deletes unrelated hour-old records. Under steady-state retention, sufficiently long exports may repeatedly fail despite every selected observation remaining available.

**Minimal fix:** Track whether retention affected the pinned selection and remaining required context. Add a blocked-output test where maintenance removes unrelated records and the export must still complete.

### M5. Scoped ZIP exports disclose unrelated provider loss details

**Location:** `src/Moav.Application/History/Export/HistoryExportBundle.cs:118–128`, `src/Moav.Gateway/Api/HistoryEndpoints.cs:110–115`

The ZIP manifest embeds recorder-wide metadata, including unfiltered gap records. Selecting provider A can disclose provider B's identifier, loss counts and gap timestamps. The manifest's contextual disclosure covers additional parent payload fields only.

This conflicts with `history.md` §Retention and export, which limits exports to selected data and disclosed context.

**Minimal fix:** Filter or redact unrelated provider details while preserving conservative overall continuity. Declare the coverage scope explicitly and test a selected provider alongside an unrelated provider's recording gap.

### M6. C# export accepts invalid successful HTTP responses

**Location:** `src/Moav.Client/Internal/RestTransport.cs:108–115,190–195`

Any successful HTTP response is copied to the destination and reported as a completed export. A proxy returning HTTP 200 with an HTML error page, or an incomplete ZIP returned through a cleanly terminated response, is accepted.

The TypeScript SDK performs additional content-type and completion checks, creating inconsistent consumer guarantees.

**Minimal fix:** Validate the expected media type before copying and verify ZIP completion using bounded streaming state. Surface malformed or incomplete exports as typed failures.

### M7. Aggregate queries can abandon their original committed boundary

**Location:** `src/Moav.Gateway/Api/AggregateHistoryEndpoints.cs:45–51,104–107`

When retention changes during an aggregate scan, the retry obtains fresh metadata and a new high-water mark.

A late observation committed during the original scan can enter the retry and change the peak, average or transition output. This contradicts T-45's original-high-water-mark acceptance criterion.

**Minimal fix:** Capture the committed boundary once before the retry loop. Keep that boundary on every retry and return an explicit retention failure if it can no longer be read safely.

### M8. TypeScript recovery retains unbounded checkpoint history

**Location:** `packages/client/src/history.ts:105–119`

`recoveryPages` retains every occurrence token in a `Set` until the entire traversal finishes. The memory requirement grows with total recovered occurrences, including observations unrelated to the restored subscription.

A long-running subscription with an old baseline can consume substantial memory during recovery even though its live overlap buffer is bounded.

**Minimal fix:** Validate progress using bounded per-page state and the current continuation position. Add a large multi-page recovery test that verifies bounded retained state.

## Low

### L1. The Latest delivery test does not exercise coalescing

**Location:** `packages/client/test/delivery.test.ts:56–75`

The test injects two already-formed batches directly into the fake hub and verifies that nonconsecutive ingestion sequences do not increment discontinuities. It never advances a delivery clock or produces multiple competing observations within a Latest interval.

An implementation that delivered every observation without coalescing would pass this test.

**Minimal fix:** Keep the ingestion-sequence assertion as a separate test and exercise Latest against a controlled gateway timeline, asserting exact delivered identities and interval boundaries.

---

**M4 exit verdict: NOT READY**

The implementation has blocking recovery, pagination and subscription-lifecycle defects, plus a potentially process-fatal aggregation memory issue. The required integrated cross-SDK exit verification is also outstanding.

This was a read-only static review. No files were edited and no test suites were executed.