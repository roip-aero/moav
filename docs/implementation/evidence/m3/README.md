# M3 SQLite feasibility

## Reproduction

Run from the repository root. No gateway, network provider or existing database is required. Both [PowerShell](../../../../scripts/history-load.ps1) and [Bash](../../../../scripts/history-load.sh) build the [console project](../../../../scripts/history-load/) in Release. Each invocation uses a new file in the OS temporary directory and removes it on exit. Reserve several GiB for the sustained run. Check the process exit code before using a result. The harness emits JSON before testing the thresholds so failed measurements survive.

```powershell
dotnet build scripts/history-load/Moav.HistoryLoad.csproj -c Release
dotnet run --project scripts/history-load/Moav.HistoryLoad.csproj -c Release --no-build -- --mode correctness --seed 53
dotnet run --project scripts/history-load/Moav.HistoryLoad.csproj -c Release --no-build -- --mode sustained --seed 53 --duration-seconds 900 --output artifacts/history-load/sustained.json
```

The wrappers accept the same arguments. For example

```bash
bash scripts/history-load.sh --mode correctness --seed 53
powershell -ExecutionPolicy Bypass -File scripts/history-load.ps1 --mode sustained --seed 53 --duration-seconds 900 --output artifacts/history-load/sustained.json
```

`sustained` (alias `measure`) paces 900 seconds with `History:Capacity=2048`. This is the measured recorder capacity and now the gateway default. Admission must reach 297 reports/s (99% of target). The 20-second `probe` diagnoses early failures. The default `check` (alias `correctness`) runs three logical seconds without pacing. The measured workload belongs outside fast verification. Run it alone on an idle disk. All input values are invented.

### Environment and method

- Windows 11 Pro 10.0.26300, Intel Core Ultra 7 265, 20 logical processors, 31.4 GiB visible RAM, Samsung SSD 990 EVO Plus 1 TB. Local runs on 2026-12-24, base `25e54f485a8e159507e122c16f513264dcf1de2a` plus T-40 changes. .NET SDK 10.0.405, .NET 10.0.16 x64, Microsoft.Data.Sqlite 10.0.16, Node 24.21.0, npm 11.19.0.
- Seed 53 for correctness and sustained verification. Earlier diagnostic runs used the default seed 40. Shared catalog and dataset revision `load-r1`. Every 200 ms the producer offers all 50 fast reports and ten of the 50 slow reports in rotation. Each fast report has 25 fields. Each slow report declares 75 fields and sends a different group of 25 each second. Integer ranges 0–9,999 and 10,000–19,999 distinguish providers. No source timestamps, entities, duplicates by ID or network transport. The target per second is 300 reports, 7,500 present measurements and 2,500 explicit absences. Longer strings, source timestamps and per-entity keys change index costs.
- One cooperative 256-entry ingestion channel, single ordered processor, live snapshot store, recorder capacity 2,048 for the seed-53 runs and 1,024 for the seed-40 diagnostics, batch maximum 100, 100 ms flush, three attempts and 60 s harness drain deadline. WAL with FULL synchronization. No retention or competing maintenance during measurement. The process used the available host resources without affinity or memory limits. The four-core and 2 GiB deployment profile, SDK traffic and telemetry export comparison remain unverified. A writer decorator times commits without lifecycle or coverage forwarding. The separate saturation check forwards loss evidence to SQLite.
- Measure rates over the producer window, including channel waits, excluding catalog preparation and final drain. `waits` and `blocked` count non-immediate channel writes and their total wait in ms. Recorder `Waits` counts idle or flush waits. Every two seconds sample both depths, outstanding batch size, oldest outstanding receipt lag, process working set and physical database and WAL lengths. These samples can miss peaks. The final status follows drain.
- P95 is the ascending observation at one-based rank ceil(0.95 × sample count), without warm-up removal. Commit latency is single-host UTC receipt through successful batch return for **each** committed report, including validation and queue time. Clock steps can affect this measure. Query durations use Stopwatch. Every two seconds query 200 fast streams in request order. From 3,300 commits onward read the first 10,000 receipt-ordered observations across those streams and resolve a returned parent by reference. Reads run on a worker concurrent with ingestion and sequentially within each sample. Repeating the same early page favors a warm cache. Missing samples use −1.
- Database bytes use page count × page size. Index bytes are a subset, counting reachable secondary and automatic index B-tree pages after a final checkpoint. The bundled SQLite has no dbstat. Fixture index keys fit locally without overflow. The WITHOUT ROWID signals tree counts as table data. Reusable bytes count freelist pages. WAL length is recorded before the measuring checkpoint. The one-hour **projection** multiplies database bytes per retained report by 1,080,000, including index and catalog overhead. Add the observed peak WAL separately as a sensitivity check. This does not predict checkpoint stalls, fragmentation or steady-state retention.

## Correctness

The [unpaced result](check.json) covers 901 generated reports including one invalid schema version. Exactly 900 accepted, 1 rejected, 900 committed and retained, 0 dropped. All 30,000 children comprise 22,500 present and 7,500 absent. [Restart checks](../../../../scripts/history-load/Checks.cs) traverse opaque positions in durable order, compare original payload values and parent references and compare the 5,000 streams in reverse request order after reopening. They check last valid values, latest absence, source isolation and restored provenance at sequence zero.

The [controlled overload](../../../../scripts/history-load/Saturation.cs) holds the first batch behind a barrier. Both queues have capacity one. Four offers produce one ingress eviction, three admissions, one recorder eviction and two commits. The survivors are sequences 1 and 3. Both one-report gaps must be readable from SQLite. A mismatch fails the process.

## Adapter revisions

The [original probe](before.json) admitted 6,000 and committed 3,944, losing 2,056 with 6,645.64 ms p95 commit latency. No full raw page was available at a sample. The writer deserialized the 5,000-signal manifest for every distinct report in each batch. [Reading once per revision per batch](../../../../src/Moav.Infrastructure.Sqlite/Writing/Batch.cs) and caching one parsed document by exact stored contents brought the [same probe](after.json) to 6,000 commits, no loss and 672.89 ms p95. Matching the document prevents stale definitions after retention and revision reuse.

New databases use 1 KiB pages to reduce writes to scattered stream leaves. The signal source index omits missing timestamps. Existing version 2 files keep their original page size and indexes. The writer keeps a 64 MiB page cache for the active recording session. Direct writes release their handles. Maintenance retains independent temporary tables. The final auto-checkpoint threshold is 64 MiB of pages. It does not cap WAL length with active readers. A bounded [receipt-time merge](../../../../src/Moav.Infrastructure.Sqlite/Reading/ReceiptMerge.cs) decodes only selected rows for 2–256 streams without previous values. Other queries keep the single-statement traversal.

## Sustained measurements

Each row offered 270,000 reports on the same schedule. Values in the four latency columns are p95 milliseconds. Commit percentiles exclude evictions. A latency pass with loss still fails the run.

| Run | Committed | Dropped | Commit | Current 200 | Raw 10,000 | Parent | Projected DB GiB/h |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Target | 270,000 | 0 | <2,000 | <100 | <500 | <200 | ≤10 |
| [Catalog cache only](catalog-cache.json) | 135,564 | 134,436 | 4,668.18 | 0.152 | 957.60 | 2.61 | 6.09 |
| [Smaller pages and session cache](optimized.json) | 263,156 | 6,844 | 3,352.61 | 0.151 | 1,013.04 | 3.06 | 5.08 |
| [Final adapter, former 1,024-slot queue](final.json) | 269,864 | 136 | 677.45 | 0.144 | 84.07 | 2.07 | 5.08 |
| [Final adapter, 2,048 slots, seed 53](sustained.json) | 270,000 | 0 | 688.02 | 0.1442 | 89.71 | 2.35 | 5.08 |

**Passed at 2,048 slots.** In 899.998968 seconds the harness offered and admitted 300.000344 reports/s. It retained all 270,000 parents, 6,750,000 present values (7,500.009/s) and 2,250,000 absences. No rejection, ingress wait, producer blocking, eviction, retry, failure or unresolved report occurred. The latency samples cover 270,000 commits by report, 449 current queries, 444 raw pages and 444 parent lookups.

| Sampled resource | At 2 s | Maximum | At 898 s |
| --- | ---: | ---: | ---: |
| Ingestion queue (256 slots) | 56 | 60 | 0 |
| Recorder queue (2,048 slots) | 2 | 540 | 0 |
| In flight | 0 | 100 | 60 |
| Oldest lag (ms) | 0.44 | 2,209.66 | 188.21 |
| Working set (bytes) | 185,212,928 | 275,578,880 | 261,292,032 |
| WAL (bytes) | 6,325,760 | 78,464,840 | 78,464,840 |

The recorder drained to zero depth, in-flight reports and lag. Database size reached 1,364,347,904 bytes including 678,345,728 index bytes and zero reusable bytes. The **one-hour projection** is 5.083 GiB for the database, or 5.156 GiB with the sampled peak WAL, within the provisional 10 GiB budget. Both queues stayed below capacity in the sampled data. It does not establish that 2,048 slots would absorb every recurrence of the earlier stall.

The first two sustained runs overlapped each other and repository verification on the same SSD. Treat them as contention diagnostics. They cannot isolate the effect of a single change. The first retained the original 4 KiB layout, unfiltered source index and per-batch connections. The second used a persistent append handle with 16,384-page auto-checkpoints. Both predated the lifecycle restriction on handle reuse. Their recording paths were active throughout. The [20-second merge probe](final-probe.json) still used that checkpoint threshold. The merge limits decoding to the winning page instead of repeatedly decoding and discarding later rows as each stream joins the result.

The final sustained runs used the revised adapter. With the former default queue an episode in the fourth minute reached 3,552 ms sampled lag and 136 recorder evictions. The 2 s sampler saw at most 924 queued reports, illustrating why overflow counters matter. There were no ingestion losses, retries or failed writes. The recorder caught up, but lost reports stayed lost. The seed-53 run doubled the recorder bound to absorb short stalls. The gateway now defaults to the measured 2,048 recorder slots. The harness uses 256 ingress slots independently of the gateway ingress default. The schedule and field distribution stayed fixed while the integer payloads changed.

Raw JSON defaults to ignored `artifacts/history-load/` and includes individual timings and two-second samples. Verification writes there. Checked-in summaries retain the original percentiles, counts, maxima over all samples and up to 60 evenly spaced samples including both endpoints. Target flags apply the current thresholds retrospectively. Missing query measurements fail paced targets. The unpaced check only evaluates correctness. Files predating explicit capacity output used 1,024 recorder slots.

## Verification and limits

On this machine the following checks passed. Run the project test command once for each test project to obtain the suite breakdown. Node emitted a DEP0190 deprecation warning from workspace tooling. The full PowerShell verification script exited 0. Run the following command from the root to repeat the integrated checks.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/verify.ps1
```

The individual checks and project-specific verification were

```powershell
dotnet restore Moav.slnx
dotnet build Moav.slnx -c Release
dotnet format Moav.slnx --verify-no-changes --no-restore
dotnet test --solution Moav.slnx -c Release --no-build
foreach ($project in Get-ChildItem tests/*/*.csproj) {
  dotnet test --project $project.FullName -c Release
}
dotnet build tests/Moav.Application.Tests/Moav.Application.Tests.csproj -c Release
dotnet format tests/Moav.Application.Tests/Moav.Application.Tests.csproj --verify-no-changes
dotnet build src/Moav.Infrastructure.Sqlite/Moav.Infrastructure.Sqlite.csproj -c Release
dotnet format src/Moav.Infrastructure.Sqlite/Moav.Infrastructure.Sqlite.csproj --verify-no-changes
dotnet build scripts/history-load/Moav.HistoryLoad.csproj -c Release
dotnet format scripts/history-load/Moav.HistoryLoad.csproj --verify-no-changes
npm ci --no-audit --no-fund
npm run lint
npm run format:check
npm run build
npm test
```

The [application suites](../../../../tests/Moav.Application.Tests/History/) exercise atomic rollback, revision preservation, concurrent reads, clock choices, durable positions, receipt retention, pressure, coverage and restoration. [Gateway tests](../../../../tests/Moav.Gateway.Tests/History/) cover raw pages, pending and expired parents, cancellation, degraded operation, recovery and drain. See the [suite matrix](../../requirements.md#m3-verification).

Raw latency covers only receipt-time signal reads without previous values. Source (the default), effective time, `IncludePrevious` and report queries were not measured.

This is the [ADR-007](../../../decisions/README.md) storage smoke workload. It makes no SDK or HTTP latency claim. M4 still owns general pagination, filtering, aggregation, export and SDK backfill. M7 owns the Benchmark provider, peak and mixed client workloads. M9 still owes distributed verification, two-hour retention and eight-hour endurance, including failure recovery and resource trends.
