# M4 exit evidence

On 2026-12-24 the tree at `367ef04` plus the T-50 test and runner additions passed the local checks below. No product code changed. The additions have run on Windows only and have not yet run in GitHub Actions. This record resolves finding H11 of the M4 gate review, the missing integrated exit evidence. See the [requirements matrix](requirements.md#requirements) for status and the [roadmap](roadmap.md#m4--history-export-and-delivery) for scope.

## Verification run

Windows 11 10.0.26300, .NET SDK 10.0.405, net10.0, Node 24.21.0 and Vitest 4.1.12.

Each of the eight test projects ran by path. `Moav.Gateway.Tests` and `Moav.Client.Tests`, which hold the new C# files, also built Release with zero warnings and passed the format check.

```powershell
dotnet test --project tests/<name>/<name>.csproj -c Release
dotnet build tests/Moav.Gateway.Tests/Moav.Gateway.Tests.csproj -c Release
dotnet build tests/Moav.Client.Tests/Moav.Client.Tests.csproj -c Release
dotnet format tests/Moav.Gateway.Tests/Moav.Gateway.Tests.csproj --verify-no-changes
dotnet format tests/Moav.Client.Tests/Moav.Client.Tests.csproj --verify-no-changes
npm run lint
npm run format:check
npm test
npm test --workspace @moav/client -- m4-parity
```

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| [Moav.Architecture.Tests](../../tests/Moav.Architecture.Tests/) | 47 | 0 | 0 |
| [Moav.Contracts.Tests](../../tests/Moav.Contracts.Tests/) | 88 | 0 | 0 |
| [Moav.Domain.Tests](../../tests/Moav.Domain.Tests/) | 34 | 0 | 0 |
| [Moav.Provider.SyntheticUavA.Tests](../../tests/Moav.Provider.SyntheticUavA.Tests/) | 56 | 0 | 0 |
| [Moav.Provider.Conformance.Tests](../../tests/Moav.Provider.Conformance.Tests/) | 78 | 0 | 0 |
| [Moav.Application.Tests](../../tests/Moav.Application.Tests/) | 368 | 0 | 0 |
| [Moav.Gateway.Tests](../../tests/Moav.Gateway.Tests/) | 190 | 0 | 1 |
| [Moav.Client.Tests](../../tests/Moav.Client.Tests/) | 300 | 0 | 1 |
| **.NET total** | **1,161** | **0** | **2** |
| [@moav/client](../../packages/client/test/) | 562 | 0 | 1 |
| [@moav/demo](../../apps/demo/) | 59 | 0 | 0 |
| **Vitest total** | **621** | **0** | **1** |

The two .NET skips are the parity gateway host and the C# parity driver, which run only under the runner. The Vitest skip is the unused role of the [TypeScript parity file](../../packages/client/test/m4-parity.test.ts). Without the runner's environment it starts the runner, so `npm test` includes parity.

Not run for M4: [verify.ps1](../../scripts/verify.ps1) as a whole, a solution-level build, Playwright, the smoke test and the history load measurements.

## Parity runner

[m4-parity.mjs](../../scripts/m4-parity.mjs) builds the two test projects, starts a [gateway host](../../tests/Moav.Gateway.Tests/History/Integration/M4ParityHostTests.cs) and runs the [C# driver](../../tests/Moav.Client.Tests/M4ParityDriverTests.cs) and then the TypeScript driver against it. Both load the same [invented dataset](../../contracts/fixtures/m4-parity/dataset.json) and delivery timelines. The runner compares each SDK with the [expected values](../../contracts/fixtures/m4-parity/expected.json) and exits nonzero on any difference.

```powershell
node scripts/m4-parity.mjs
```

The recorded runs started it through the `npm test` wrapper above, not by this direct command.

Normalization removes representation differences only: timestamp formatting, lineage and cursor tokens, generated gateway session IDs and omitted versus null optional fields. Values and `data` payloads keep explicit nulls.

### Expected and actual

Every row matched in both SDKs except the two listed under [SDK differences](#sdk-differences).

| Area | Expected and observed |
| --- | --- |
| Stream order and predecessors | Source-time rows for two streams, one with a preceding row. Received, effective, duplicate, validity and flag filters returned the listed rows |
| Page traversal | Source 1 page, then 6 with a small limit. Received 12, effective 4 and reports 6 pages. No missing or repeated rows |
| Buckets | Counts, average, first, last, minimum and maximum matched, including an empty bucket, an average of `9223372036854775808` and `9007199254740993.000000000001` |
| Transitions and coverage | Boolean and enum transitions matched. Coverage was partial with `recordingOverflow`, 2 lost |
| Parent revisions | Parents resolved to their original revisions `m4-r1` and `m4-r2` |
| CSV | 10 parsed rows, 9 with duplicates excluded. Null and absent stayed distinct |
| ZIP | Catalog, manifest, two schemas and both NDJSON files. 10 signals, 10 reports, `complete: true` |
| Every observation | Six occurrences, repeats included, for signals and reports |
| On change | Four occurrences for signals and reports |
| Latest | Two coalesced occurrences for signals and reports |
| Replacement | Rejected replacement returned `UNKNOWN_STREAM` and kept prior settings. Accepted replacement reached revision 2 with a 2-item snapshot |
| Injected gap | `queueOverflow`, 6 lost, subscription closed. Resubscribe returned 6 snapshot items |
| Reconnect | Snapshot and live-only delivered 1, 2, 5. Historical backfill delivered 1 to 5 and reported complete |
| Unusable checkpoint | Expired and foreign checkpoints delivered current state only and reported incomplete |
| Restart | Strict-after recovery resumed after the processed checkpoint through a pinned boundary across two revisions. Coverage across the restart was unknown |
| Retention and new lineage | Explicit `CHECKPOINT_EXPIRED` with partial coverage, and `CHECKPOINT_FOREIGN`. Snapshot recovery worked in both |
| Leaks | Zero subscriptions, streams and delivery loops after every scenario |

### SDK differences

The runner pins these per SDK, so a change in either fails the run.

- After a successful historical backfill, the C# handle's snapshot holds current state. The TypeScript `handle.snapshot` resolves empty. [recovery.test.ts](../../packages/client/test/recovery.test.ts) asserts the TypeScript request without a snapshot, and the [API recovery text](../specification/api.md#recovery) does not settle which is right. This stays open under REC-01.
- For a foreign checkpoint, C# reports `CHECKPOINT_FOREIGN` and TypeScript reports "Storage lineage changed". Both report `CHECKPOINT_EXPIRED` for an expired one and mark recovery incomplete.

## Restart and coverage

[M4RecoveryTests](../../tests/Moav.Gateway.Tests/History/Integration/M4RecoveryTests.cs) runs without the runner against temporary SQLite databases.

- A processed checkpoint recovered strictly after its position through a pinned boundary after a restart with a compatible new revision.
- Retention expiry and a new database lineage failed explicitly.
- Recorded loss read as partial.
- A copy of a running database, without a clean stop, read as unknown. This simulates a crash and does not kill a process.
- A silent source kept complete recording coverage while current state showed no latest value. Source activity and recorder continuity are reported separately. There is no health or diagnostics route yet.

## Cleanup

- The host creates its databases in one temporary directory. On shutdown or a test failure it disposes every gateway and deletes the directory. It gives up after five minutes.
- The runner kills the process tree of anything it spawned on failure, timeout, `SIGINT` or `SIGTERM`. Timeouts are 300 s per build, 360 s for the host, 180 s for the C# driver and 210 s for the TypeScript driver.
- A killed host cannot run its own cleanup, so its `moav-m4-` temporary directory can remain.
- Raw outputs and logs go to the ignored `artifacts/m4-parity/` folder, which each run replaces.

## Cursors, numbers and exports

- A history cursor lasts 15 minutes from the first page. Later pages do not extend it. Cursor protection keys are held in memory, so a cursor does not survive a gateway restart.
- Averages are computed in decimal arithmetic with at least 28 fraction digits, or more when an input has more. They round half to even and drop trailing zeros. Only valid, present values that are neither duplicate nor out of order aggregate. Values past 512 digits fail.
- CSV has no trailer or row count. Both SDKs check the media type, the content length when one is sent, a final newline and 17 fields per row. A chunked CSV cut exactly between rows cannot be detected from content.
- A ZIP is complete only with its central directory and a final `manifest.json` carrying `complete: true`. Callers must treat an export file as temporary until the SDK call succeeds.
- CSV rows are grouped by stream within each 256-row export page. They are not sorted by time across the whole file.

## M3 feasibility prerequisite

The [M3 record](evidence/m3/README.md#sustained-measurements) passed its sustained 15-minute run at 2,048 recorder slots: 270,000 of 270,000 reports, four p95 targets met and 5.08 GiB per hour projected. No prerequisite for M4 is unresolved, with these limits:

- Raw latency covers only receipt-time signal reads without previous values. Source time, effective time, `includePrevious` and report queries were not measured.
- M4 took no aggregation, export or SDK latency measurements. The parity run is a correctness check on a small dataset.

## Left to later milestones

| Stage | Obligation |
| --- | --- |
| M5 | Request and health subscriptions, operations and their routes |
| M6 | Packaging, BFF, anonymous ceilings under REC-01, full SDK parity including the backfill snapshot difference |
| M7 | Real B and station providers, scenarios, Benchmark provider |
| M8 | Investigation workflows over history in the demonstration |
| M9 | Query and export benchmarks, peak and mixed load, two-hour retention, eight-hour endurance, the 4-core 2 GiB profile, deployment matrix |

The REST table in the [API specification](../specification/api.md#rest-under-api-v1) lists more routes than the gateway serves. Of the system routes only `/system/info` exists. Capabilities, provider, health and diagnostics are missing, so API-01 stays partial.
