T-64 is done: H1, H4 and the long-lived-subscription issue are fixed in both SDKs and the recorder, and changes are left uncommitted.

**Acceptance criteria**

1. **All findings fixed, with regression tests**
   - **H1 (healthy gateway):** both SDKs now retry `unknown` coverage with no gaps on the same pinned range until the recovery deadline. `partial` or gaps still fail at once. The checkpoint now advances while reports are in flight, including when the client clock is ahead.
   - **H4 (waiting forever):** lag and `degraded` no longer decide completeness.
   - **Long-lived subscriptions:** old or unrelated commits are skipped instead of failing recovery.
   - **Tests:** both SDKs have a client-clock-ahead test against the real SQLite recorder. The new tests fail when I put the old behaviour back. I did that with temporary edits rather than a full revert, because `git apply` needed approval.
2. **No regressions:** three consecutive runs passed.

   | Suite | Passed |
   |---|---|
   | TypeScript client | 561 |
   | Other npm workspace suite | 59 |
   | .NET Application | 368 |
   | .NET Gateway | 185 |
   | .NET Client | 300 |

   The build has 0 warnings, and `dotnet format`, lint and Prettier are clean.
3. **`Moav.slnx` and `Directory.Packages.props`:** untouched, and all edits are in files you listed.

**Fixes beyond the findings**
- A report evicted from the ingestion channel stopped all later checkpoints.
- C# asked for coverage of the whole window, so a recently started gateway could never complete. It now asks from the interruption, like TypeScript.
- C# relied on old commits to detect an outage longer than the window, so it now tracks the interruption time itself.

**Changed behaviour**
- If coverage stays `unknown` until the deadline, C# now recovers no history. Before, it delivered what it could and marked it incomplete.

**Remaining limits (follow-ups)**
- **After a write failure:** the recorder still reports every later range as `unknown`, so backfill times out until the gateway restarts.
- **Long-lived subscriptions:** the checkpoint still doesn't advance during live delivery. A very long one can time out while paging, or hit an expired checkpoint.
- **Clock skew:** if the client clock is ahead and the stream was quiet before the outage, a gap early in the outage could fall outside the requested range. If it is behind, a report received just before resubscribing could be missed if it is still uncommitted after the second scan.
