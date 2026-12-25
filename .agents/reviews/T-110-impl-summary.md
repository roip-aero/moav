Both findings (C1, H1) are fixed. In a 15-minute M9 harness run at 300 reports/s, history now records **all 271,291 admitted reports**; the same run on the unchanged code lost 66%. One AppHost test failed intermittently, detailed below, and I couldn't run the npm checks.

**C1: history loss**
- **Main cause:** the two per-stream indexes on the `signals` table. On its own the store managed only about 200–390 reports/s. Without those indexes it manages about 2,200–2,700.
- **Schema v3:** both indexes are dropped, and signal queries now go through the report indexes, using a new `streams` table.
- **Gap records:** consecutive losses are merged into one counted gap and committed in the same transaction as the next batch.

**H1: "unknown" after one failure**
- Uncertainty now covers only the affected interval. It clears once the gap is stored, and checkpoints and the clean-stop marker resume.
- If the gap write fails, the gap stays queued and is retried.

**Before and after, same machine, 15 minutes at 300/s**

| | Before | After |
|---|---|---|
| Reports missing from history | 179,909 of 271,095 | **0 of 271,291** |
| Admission to commit, p95 (target < 2 s) | about 8.5 s | about 0.22 s |
| Write-ahead log size | 998 MiB | 78 MiB |
| 20-series one-hour query, p95 (target < 2 s) | over 30 s (timeout) | about 10–11 s, **still fails** |

The smoke run also lost nothing, including the 1,500/s peak burst (the recorded M9 evidence lost 11,228 there). The series query target is finding H2, which I didn't take on. Results are in `artifacts/load/before-15m.json` and `after-15m.json`.

**Acceptance criteria**
- **Regression tests:** the 7 recorder tests for gap merging and recovery fail on the old recorder and pass now. A new test also rejects any signal index that would bring back the write cost.
- **Build and format:** 0 warnings, and `dotnet format --verify-no-changes` is clean.
- **Tests:** I ran the full solution six times (2,438 tests, 4 skipped). Four runs were clean and two had one failure each.
    - The one I identified is `One_trace_spans_the_bff_and_the_gateway_and_bff_logs_carry_no_payload`, at `DistributedTests.cs:103`. I didn't capture the name in the other run.
    - It searches the BFF logs for the digits of live readings. I think a timestamp matched by chance, but I haven't confirmed that or tried it on the old code.
- **npm checks:** not run. `npm ci` needed approval that I didn't have, and this worktree has no `node_modules`. No npm or TypeScript files changed.
- **Protected files:** `Moav.slnx` and `Directory.Packages.props` are untouched, and nothing is committed.

**Before you merge**
- **One-way upgrade:** older builds can't open a v3 database. Upgrading a large existing one will also slow that first startup.
- **Slower path, not load-tested:** if signals carry their own source timestamps, queries by source time now sort that stream's retained rows.
- **Retention rejections:** the one-hour query now finishes, so retention can interrupt it. The 15-minute run had 11 `CURSOR_RETENTION` rejections, which is the documented response.
- **Changed tests:** I updated three existing tests for the new behaviour: the checkpoint-after-write-failure case, the signal query plan, and the "newer schema" version number.

The main changes are in `HistoryRecorder.cs`, and in `Schema.cs`, `Queries.cs` and `Batch.cs` in the SQLite project. The new tests are in `RecorderEvidenceTests.cs` and `SignalReadPathTests.cs`.
