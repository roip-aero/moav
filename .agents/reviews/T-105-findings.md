APPROVED

All four round-1 blockers are fixed, and I found no new blocking defect. This was a read-only review. `git diff` and `git status` needed approval, so I read the worktree files directly. I could not confirm that nothing outside the listed paths changed. I ran none of the verify commands, so the build, format, smoke and test results are the implementer's.

### Round-1 blockers

| Id | Status | Fix | Guard |
| --- | --- | --- | --- |
| B1 | Fixed | `ReceivedAt` is null until a stream delivers. `Silent` (`StreamTracking.cs:87-88`) flags streams that never delivered or were quiet longer than interval + 1.5 s. The longest limit, 4.5 s, is shorter than smoke's 6 s phases (`Program.cs:91`). The check runs in every measured and burst phase (`Run.cs:154`, `:252`). `Unexplained` now caps what a dropped batch can excuse. | `SelfCheck.Streams` |
| B2 | Fixed | `HistoryAccounting.cs` counts every sequence break exactly, including the tail, and no longer depends on a clean stop. The not-yet-admitted allowance comes from the queue depth sampled at stop (`Verdicts.cs:81`). | `SelfCheck.HistoryAsync` (databases written by the real store) and `SelfCheck.Stop` |
| B3 | Fixed | Short pages are counted, sized, written to each phase and raised as findings. The row becomes `incomplete` instead of `pass` (`Verdicts.cs:30-33`). | `SelfCheck.RawPages` |
| B4 | Fixed | The README gives p95 ranges and miss counts for all six targets in both endurance runs. | Checked against the JSON |

`--smoke` runs the self-check first and exits nonzero if any check fails (`Program.cs:18-25`).

**Evidence I cross-checked:**
- **15-minute run:** 90,546 stored + 180,462 missing = 271,008 admitted. The missing total equals 2,552 counted + 157,887 outside coverage + 20,023 under compacted rows.
- **115-minute run:** the listed target failures match the JSON. So does the inferred short-page count, 80 of 231 in 15 of 23 windows.
- **SDK receipt:** the only miss in the smoke, benchmark and endurance files I searched is the 1,272.6 ms window in `smoke-slow-receipt.json`, as the README says.

### Non-blocking notes

1. **A compacted row can excuse uncounted loss after it** (`HistoryAccounting.cs:116`).
   ```csharp
   u.End >= (counted > 0 ? first : through) - Tolerance.Ticks
   ```
   - If a break has some counted loss, the compacted row only has to reach the first counted report. Everything uncounted in that break then becomes `Unknown`, even loss after the last counted report that coverage claims as complete.
   - This affects only a break at the end of a compacted row, so systematic silent loss would still fail elsewhere.
   - To close it, treat the remainder as undisclosed when `through - last > Tolerance`, and add a self-check that combines a compacted row with an under-counted break.

2. **Loss at the very start is skipped once retention has run** (`HistoryAccounting.cs:134`).
   ```csharp
   if (sequence > previousSequence + 1 && !(expired && reports == 0))
   ```
   - Endurance seeds one hour of history and keeps 60 minutes, so seeded rows can expire early and set `expired`. Gateway reports lost before the first stored one would then be left out of `Missing`.
   - It did not happen in `endurance-15m.json`, because the totals above add up exactly.
   - Reporting `accepted - reports - missing` as an explicit "expired or unexamined" count would make it visible.
