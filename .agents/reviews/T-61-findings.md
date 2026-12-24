### H1. Real gateway coverage prevents ordinary reconnect backfill

**Location:** `src/Moav.Gateway/Runtime/HistoryRuntime.cs:103–111`, `src/Moav.Infrastructure.Sqlite/Writing/Recording.cs:115–117`, `packages/client/src/recovery.ts:35–40`, `src/Moav.Client/Internal/Backfill.cs:139–148`

The gateway advances durable continuity evidence once a minute. Both SDKs request coverage ending at the current reconnect time. Between checkpoints, SQLite reports that interval as unknown, even when the recorder is healthy and all relevant observations have committed.

TypeScript immediately abandons backfill and requests a snapshot. C# marks recovery incomplete. The mocked recovery tests supply complete coverage directly, concealing this integration failure.

**Minimal fix:** Establish a safe recorder checkpoint for the requested recovery boundary before evaluating coverage, or wait for sufficient positive evidence within a bounded deadline. Test reconnect against the actual SQLite recorder between maintenance ticks.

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

### H8. TypeScript can deliver obsolete buffered revisions after replacement

**Location:** `packages/client/src/subscription.ts:342–355,557–563,1038`

Queue a revision-one observation for stream A without attaching a consumer. Replace the selection with stream B, complete the revision-two snapshot, then start iteration.

`#reset` clears pending snapshot delivery but retains the iterator backlog and callback outbox. The consumer can receive A after the replacement has taken effect. This violates the obsolete-revision rule and differs from C# replacement behavior.

**Minimal fix:** Remove obsolete entries from every delivery backlog when accepting a replacement, or validate their identity immediately before publication. Account for discarded entries explicitly.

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

### M8. TypeScript recovery retains unbounded checkpoint history

**Location:** `packages/client/src/history.ts:105–119`

`recoveryPages` retains every occurrence token in a `Set` until the entire traversal finishes. The memory requirement grows with total recovered occurrences, including observations unrelated to the restored subscription.

A long-running subscription with an old baseline can consume substantial memory during recovery even though its live overlap buffer is bounded.

**Minimal fix:** Validate progress using bounded per-page state and the current continuation position. Add a large multi-page recovery test that verifies bounded retained state.

### L1. The Latest delivery test does not exercise coalescing

**Location:** `packages/client/test/delivery.test.ts:56–75`

The test injects two already-formed batches directly into the fake hub and verifies that nonconsecutive ingestion sequences do not increment discontinuities. It never advances a delivery clock or produces multiple competing observations within a Latest interval.

An implementation that delivered every observation without coalescing would pass this test.

**Minimal fix:** Keep the ingestion-sequence assertion as a separate test and exercise Latest against a controlled gateway timeline, asserting exact delivered identities and interval boundaries.

---

**M4 exit verdict: NOT READY**

The implementation has blocking recovery, pagination and subscription-lifecycle defects, plus a potentially process-fatal aggregation memory issue. The required integrated cross-SDK exit verification is also outstanding.

This was a read-only static review. No files were edited and no test suites were executed.


Note on H1: the gateway side of H1 is fixed in a parallel task (T-63). In this task, change the SDK only where its own backfill or coverage handling is wrong according to the spec, and test it against the documented contract.
