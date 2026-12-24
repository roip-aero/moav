### H1. Reconnect backfill can still fail on a healthy gateway

**Remaining gap:**
- `CheckpointAsync` silently does nothing while any admission is in flight (`HistoryRecorder.cs:174-177`). With uncommitted items, it only advances to the oldest one.
- The endpoint skips the checkpoint when the requested `to` is later than gateway time (`HistoryEndpoints.cs:89`). The SDKs take `to` from the client clock, so a client that is slightly ahead can get `unknown` coverage.
- TypeScript throws at once on any status other than `complete` (`recovery.ts:43-50`).
- C# rechecks only once, after at most 1 s, and with no delay if lag was 0 (`Backfill.cs:227-231`).

**Minimal fix:** In both SDKs, retry `availability` for the same pinned range while coverage is `unknown` with no gaps, with a short delay, until the existing recovery deadline. Still fail at once on `partial` or gaps. Test `unknown` several times followed by `complete`, and a client clock ahead of the gateway, against the real SQLite recorder.

### H4. TypeScript recovery can still wait forever for a quiet gateway

**Remaining gap:**
- The fixed boundaries are in place, but the second pass loops until `!degraded && recordingLagMs == 0` (`recovery.ts:51-52`).
- Under continuous writes, lag may rarely be exactly 0.
- `degraded` stays set after any recorder loss or failure for the life of the process (`HistoryRuntime.cs:25`). After one, every TypeScript backfill polls until it times out, even if the loss is outside the requested range.
- C# doesn't loop, but marks recovery incomplete for the same two conditions (`Backfill.cs:152,233-236`).

**Minimal fix:** Decide from the pinned interval's coverage alone. `complete` with no gaps already means everything received before `to` is committed, because the checkpoint stops at the oldest uncommitted receipt. Remove the lag and `degraded` conditions in both SDKs. Add tests with permanently nonzero lag and with `degraded: true` but complete coverage.

### Outside the listed findings
Historical backfill probably reports incomplete for any subscription that has been live longer than `durationMs`. The checkpoint does not advance during live delivery, so the scan meets commits older than the window. C# flags this and carries on (`Backfill.cs:191-194`). TypeScript throws, even if the old commit belongs to an unrelated stream (`recovery.ts:60-61`), and falls back to a snapshot. This follows from the code but I haven't reproduced it, and no test I saw covers a long-lived subscription. It is worth a follow-up task.


Also see the original findings H1 and H4 in .agents/reviews/M4-gate-review.md. Fix the "Outside the listed findings" issue too: backfill must not report incomplete or throw because of commits from unrelated streams or from outside the requested range.
