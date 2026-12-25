### C1. History loses most reports at the supported sustained rate
**Where:** `src/Moav.Application/History/Recording/HistoryRecorder.cs:297` and `:363-366`, `src/Moav.Infrastructure.Sqlite/Writing/Recording.cs:74`, `src/Moav.Infrastructure.Sqlite/Storage/SqliteHistoryStore.cs:58`

```csharp
gaps.Enqueue(new(new(start, start.AddTicks(1)), reason, uncertain, 1));
...
foreach (var gap in evidence)
{
    token.ThrowIfCancellationRequested();
    if (!await TryStoreAsync(() => coverage!.RecordLossAsync(gap, token), token).ConfigureAwait(false))
```
```csharp
configure.CommandText = "PRAGMA busy_timeout=250; PRAGMA synchronous=FULL;";
```

**Failure:** `verification.md:12-13` sets the supported load at 300 reports/s sustained and 1,500 reports/s for 10 s.

| Run | Evidence | Reports missing from history |
| --- | --- | --- |
| 15 min at 300/s | `endurance-15m.json` | 180,462 of 271,008 (67%) |
| 115 min at 300/s | `retention-115m.json` | 1,528,899 of 2,077,227 (74%) |
| Peak burst | `smoke.json` | 11,228 in the burst phase |

Each evicted report queues its own gap. Each gap is then committed in a separate `synchronous=FULL` transaction before the next report batch is written, so overflow slows the writer and causes more overflow. The code clearly does this, but no experiment has isolated how much of the loss it causes. The first loss at about 165 s suggests that write cost also grows with database size.

**Minimal fix:**
1. Merge queued gaps with the same reason into intervals with a count, without bridging committed receipts.
2. Write them in one transaction, ideally the next batch's.
3. Profile the remaining slowdown as the database grows.
4. Rerun the sustained and peak workloads.

### H1. One uncertain event makes all later history "unknown" until restart
**Where:** `HistoryRecorder.cs:81`, `:85-92`, `:210`, `:414-415`; `src/Moav.Gateway/Api/HistoryEndpoints.cs:149`

```csharp
return uncertainFrom < interval.To;
```
```csharp
if (uncertainFrom is null || receipt < uncertainFrom)
{
    uncertainFrom = receipt;
}
```
```csharp
Bound(uncertainFrom);
```
```csharp
MarkUncertain(item.Report.ReceivedTimestamp);
AddGap(item.Report.ReceivedTimestamp, "writeFailure", uncertain: true);
```

**Failure:** `uncertainFrom` is never cleared.
- Suppose one batch fails all its write attempts during a brief disk stall, and storage then recovers. Every later report commits correctly.
- Any availability query ending after the stall still returns `unknown`. Checkpoints stay pinned at the stall, and the clean-stop marker is withheld.
- This happens even though the failed batch also queues its own bounded, durable gap.
- `history.md` requires unprovable **intervals** to be marked unknown, not everything after them.
- The 15-minute run fits this pattern: coverage ends about 2.5 minutes in, and 157,887 missing reports lie outside it.

M9 changed only five lines of this file, so most of this logic predates the milestone. It still blocks the failure-recovery exit.

**Minimal fix:** track uncertainty as a bounded interval. Once an uncertain gap covering it has been stored, clear it and let checkpoints resume. In the write-failure path, call `MarkUncertain` only if the gap can't be queued or stored. Add a test that fails one batch, recovers, and expects later intervals to be `complete`.

