The 20-series one-hour query now meets its target: **p95 went from 11,915 ms to 1,518 ms** (target < 2,000 ms) in a 5-minute load run, with history lost 0. Nothing is committed.

**Cause:** an hour holds about 354,000 rows for those 20 signals, read in 346 pages of 1024. Each page re-scanned everything the earlier pages had already read, then opened a new database connection and ran 20 separate cursors.

**Fix, all in the SQLite project:**
- Each page now starts its index scan where the last one ended.
- Signals carried by the same report share one statement.
- Repeated per-report fields are read once.
- Up to 4 read connections are reused, only while the recorder is running.

I also made a small speed-up to the averaging code in `NumericAccumulator.cs`.

**5-minute load run, same machine, p95 in ms**

| Row | Target | Before | After |
|---|---|---|---|
| 20 series, one hour, 500 buckets | < 2000 | **11,915 (fail)** | **1,518 (pass)** |
| Raw page of 10,000 | < 500 | 164 | 105 |
| Current query | < 100 | 18 | 13 |
| Parent lookup | < 200 | 63 | 23 |
| Admission to commit | < 2000 | 234 | 217 |
| Admission to SDK receipt | < 250 | 110 | 110 |
| History lost | 0 | 0 | 0 |

The raw page row reads `INCOMPLETE` both before and after, because a few pages held fewer than 10,000 rows. Both runs also had a few `CURSOR_RETENTION` rejections (3 before, 2 after).

**Acceptance criteria**
- **Latency target:** met in the run's single window. I did not run the 15-minute version.
- **Identical results:** the bucket output for the profiling dataset matched the old code's exactly. Existing tests pass unchanged.
- **New tests:** they compare paged reads and buckets against the in-memory reference store, including empty buckets, flag filters, a signal moved between reports, and connection release. A gateway test covers gaps and unknown coverage across pages.
- **Schema:** no schema change or migration, so existing databases work as they are.
- **Projects and packages:** none to add. `Moav.slnx`, `Directory.Packages.props` and `HistoryEndpoints.cs` are untouched.
- **Checks:** Release build has 0 warnings, and `dotnet format --verify-no-changes` is clean on all five projects. Application tests pass 627 of 627; gateway tests pass 482 with 2 skipped. There was no npm work, and no T-113 findings file to address.

**Before you merge**
- **Debug code on `main`:** `Schema.cs` ran any SQL placed in a `PROF_DROP` environment variable at startup. It came in with the T-110 commit (`2258a45`), and I removed it.
- **What the fast path covers:** queries by received time, without a previous value, for 2 to 256 signals. Effective-time queries, and source-time queries where signals carry their own timestamps, can still slow down sharply over a full hour. I didn't measure them.
