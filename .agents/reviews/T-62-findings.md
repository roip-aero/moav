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

### M6. C# export accepts invalid successful HTTP responses

**Location:** `src/Moav.Client/Internal/RestTransport.cs:108–115,190–195`

Any successful HTTP response is copied to the destination and reported as a completed export. A proxy returning HTTP 200 with an HTML error page, or an incomplete ZIP returned through a cleanly terminated response, is accepted.

The TypeScript SDK performs additional content-type and completion checks, creating inconsistent consumer guarantees.

**Minimal fix:** Validate the expected media type before copying and verify ZIP completion using bounded streaming state. Surface malformed or incomplete exports as typed failures.



Note on H1: the gateway side of H1 is fixed in a parallel task (T-63). In this task, change the SDK only where its own backfill or coverage handling is wrong according to the spec, and test it against the documented contract.
