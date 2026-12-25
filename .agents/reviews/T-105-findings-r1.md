BLOCKERS

### B1. The smoke run cannot detect a dead interactive stream or client
`scripts/load/Consumers.cs:114-116`, `:217-219`, `:229-235`; `scripts/load/Run.cs:355`; `scripts/load/Program.cs:80`

```csharp
var quiet = TimeSpan.FromSeconds(8);
stalled += reading.Streams.Values.Count(s => now - s.ReceivedAt > quiet);
...
if (reading.Mode != DeliveryMode.Latest && state.Scheduled is { } previous)
{   reading.Missing += ...
```

**Scenario:**
- Interactive clients only use `Latest`, so `Missing` is always 0 for them. The 8 s stall check is their only per-stream loss check.
- `ReceivedAt` starts at construction time, and smoke's phases last 4 s and 3 s. `smoke.json` (`observations / observationsPerSecond`) shows consumers connected for only 3.5–5.0 s in every sustained and recovery phase. `stalledStreams` therefore cannot be anything but 0 there.
- Suppose one of the 15 clients, or half of each client's streams, receives nothing. The run still exits 0, because the remaining check (`summary.Observations == 0`) covers the whole group.
- Backend streams have the same gap. A stream that never delivers has no `previous`, so `Missing` stays 0.
- The Mixed peak burst does not close this. Its consumers were connected for about 10 s, so only streams that die in the first 2 s would be caught.
- The acceptance criterion says `--smoke` "exits nonzero on unexplained loss".

**Fix:**
- Track whether each stream has received anything, and fail any stream that has not by the end of the phase.
- Derive the stall limit from the report interval plus a margin, and keep it shorter than the shortest phase.
- Compare `Missing` with the disclosed amount. At `:96-102`, a single dropped batch currently excuses any number of missing observations on that subscription.

### B2. The history-loss check is switched off in every run that loses history
`scripts/load/Run.cs:313`, `:321`, `:468-474`

```csharp
if (stored.SilentHoles > 0 || missing > 0 && stored.Counted < missing && stored.CleanStop)
```
```sql
AND EXISTS (SELECT 1 FROM coverage c WHERE c.start<=hole.received AND c.end>hole.next_received)
AND NOT EXISTS (SELECT 1 FROM gaps g WHERE g.start<=hole.next_received AND g.end>hole.received)
```

**Scenario:** The count comparison only applies when a clean stop was recorded. Every launch with loss in the evidence has `cleanStopRecorded:false`, so uncounted loss is never compared with anything:

| Run | Missing from history | Counted in gap rows |
| --- | --- | --- |
| `smoke.json`, Mixed peak | 13,032 | 5,841 |
| `endurance-15m.json` | 174,430 | 2,001 |
| `retention-115m.json` | 1,528,899 | 5,197 |

That leaves `SilentHoles`, which misses real undisclosed loss in three ways:
- **Undercounted gap:** a hole of 500 reports passes if any gap row touches it, even one with `lost_count` 1. Retention also merges old gaps into one wide `compacted` row (`Recording.cs:67-69`), which can hide every hole beneath it.
- **Partly covered hole:** if coverage ends inside a hole, the lost reports before that point are claimed as complete but are not flagged.
- **Missing tail:** loss after the last stored report has no `next_sequence`, so it is never examined.

Separately, line 313 accepts up to 2,100 generated reports as "not yet admitted", without even a finding. Smoke's sustained launches generate only about 4,400–5,100 reports.

The README headline "No silent loss found" relies on this check and does not say that about 99% of the endurance loss is uncounted.

**Fix:**
- Ingestion sequences are contiguous, so compute the exact number missing in each hole, including the tail.
- Where a hole overlaps coverage, require the gap rows to account for the missing reports. Otherwise require the reports to fall outside coverage.
- Treat `compacted` rows as "unknown", and report the uncounted total and where coverage ended.
- Bound the not-yet-admitted allowance by the queue depth actually sampled at stop.

### B3. Short raw pages are silently dropped, and the row is still reported as a pass
`scripts/load/Queries.cs:65-72`

```csharp
if (items.Count == RawItems) { into.RawPage.Add(elapsed); }
else { Interlocked.Increment(ref into.ShortRawPages); }
```

**Scenario:**
- `ShortRawPages` is never read anywhere, so it does not reach the JSON, the findings or the console.
- A one-minute query over 200 signals at 5/s should have about 60,000 observations available. A page under 10,000 means most of that minute is missing from history.
- Timeouts are recorded as raw-page samples, and a 410 would also skip the parent lookup. Short pages are therefore the only explanation for the difference in counts below.

| Run | Raw-page samples | Current-query samples | Raw-page verdict |
| --- | --- | --- | --- |
| `endurance-15m.json`, window 1 | 6 | 10 | pass |
| `retention-115m.json`, windows 17 and 20 | 2 | 10 | pass |
| `retention-115m.json`, windows 18 and 19 | 3 | 10 | pass |

README line 79 says "the endurance windows have about 10 samples per query row", which is wrong for this row.

**Fix:** Write the short-page count and sizes to each phase and raise a finding when it is nonzero. Do not give a plain "pass" when pages were discarded. Correct the README.

### B4. The README omits target failures recorded in the 115-minute run
`docs/implementation/evidence/m9/performance/README.md:3-5`, `:89-97`

> "History loses reports at the sustained rate and in the peak burst, and three targets fail."

**Scenario:** `retention-115m.json` records p95 failures for three targets that the README never reports as missed:

| Target | Limit | Failing windows (p95) |
| --- | --- | --- |
| Current query | 100 ms | 127.8, 225.4 and 251.9 ms |
| Raw page | 500 ms | 737.2, 618.3 and 657.8 ms |
| Parent lookup | 200 ms | 211, 539 and 288.1 ms |

- Together with commit latency and the series query, five of the six latency targets fail somewhere in the evidence.
- The 115-minute row and its failure list mention only database size, working set, the 410 and the 295/s window. A reader would conclude that these three targets hold under endurance.
- The implementer's summary does mention that some windows miss. The README is the required evidence, and DOC-01 requires it to give "results, failures and limits".

**Fix:** Add the per-window p95 range and the number of failing windows for all six targets in both endurance runs. Correct the "three targets fail" statement.

---
**Review limits:** `git diff` and Python needed approval in this session, so I read the files in the worktree directly and could not confirm that nothing outside the listed paths changed. I did not run any of the verify commands. I found no blocking defect in the process-kill tests.
