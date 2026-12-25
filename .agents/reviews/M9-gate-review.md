# M9 gate review: hardening and release

**Basis:** this review comes from reading the diff, the full files and the recorded evidence. I didn't run any build, test, coverage, load or CI script. The loss totals and run statuses below match the evidence JSON. The latency figures and WAL sizes come from the evidence README.

I found no crash or unobserved-exception defect, and nothing in the origin allowlist, configuration validation, log/telemetry redaction, Compose port exposure or `verify-clean.mjs` isolation. The performance README discloses C1, H2 and H3 itself. They are listed because they fail the M9 exit, not because the evidence hides them.

## Critical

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

## High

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

### H2. Release latency targets are missed, two of them by a wide margin
**Where:** `docs/specification/verification.md:24` and `:27`; `docs/implementation/evidence/m9/performance/README.md`, "Targets in the endurance runs"

```text
| Admission to commit | < 2000 | 8,752 to 9,997 | **3** | 8,025 to 19,021 | **23** |
| 20 series, one hour, 500 buckets | < 2000 | 30,015 | **3** | 30,008 to 30,029 | **23** |
```

**Failure:** a client plotting 20 series over an hour hits the SDK's 30 s timeout and gets no result. Both targets were missed in every window of both endurance runs. Current-query, raw-page and parent-lookup p95 also missed in some windows.

**Minimal fix:** fix C1 first, because commit latency follows the recorder backlog. Then profile the series query plan, reduce the rows it scans (for example with pre-aggregated buckets), and rerun.

### H3. The required two-hour and eight-hour runs don't exist
**Where:** `docs/specification/verification.md:30`; `docs/implementation/evidence/m9/performance/README.md`, "Endurance and retention"

```text
| 115 min, 60 min retention | **failed, exit 1** | 1,528,899 / 2,077,227 | ...
| 2 hours | **not run** | | ...
| 8 hours (release) | **not run** | | |
```

**Failure:** the specification requires "two-hour retention and eight-hour release endurance tests". The longest run failed and was not repeated after the harness was fixed. It also used the first harness, whose `undisclosedHoles: 0` can't show that no loss was silent. A leak or silent loss that appears only over several hours would ship undetected.

**Minimal fix:** after C1 and H1, run both durations with the fixed harness and commit the results.

## Medium

### M1. The load and endurance jobs pass when the supported workload fails
**Where:** `scripts/load/Program.cs:126` and `:194`, `scripts/load/Run.cs:309`, `.github/workflows/ci.yml:154`

```csharp
status = failures.Count > 0 ? "failed" : findings.Count > 0 ? "passed-with-findings" : "passed",
...
return failures.Count == 0 ? 0 : 1;
```
```csharp
findings.Add($"History loss under the supported workload (reports lost per phase: "
```

**Failure:** disclosed history loss and missed latency targets are only findings, so they never change the exit code. The 15-minute run lost 67% of its reports and exited 0. A regression to 95% loss would leave `load-smoke` and the scheduled endurance job green. The README documents this meaning, but a green job still can't serve as release evidence.

**Minimal fix:** add a `--release` mode, used by `endurance.yml`, in which any supported-workload loss or missed target is a failure. For `load-smoke`, gate on a recorded loss ceiling, as the coverage gates do.

### M2. No CI job runs the Playwright suite for the served demo
**Where:** `.github/workflows/ci.yml:126` and `:142-144`

```yaml
- run: npm run test:e2e --workspace @moav/demo
```
```yaml
- run: node scripts/compose-check.mjs --self-test
- run: node scripts/compose-check.mjs
- run: node scripts/compose-smoke.mjs
```

**Failure:** `deploy/README.md:29` names `deploy/e2e/playwright.config.ts` as the check for the served demo's states, recovery, accessibility and page width. No workflow calls it. An nginx or image change that breaks the served demo's recovery or accessibility would pass CI. This is separate from the accepted local Docker deferral, since the `compose` job already uses Docker.

**Minimal fix:** in the `compose` job, add `npm ci`, the browser install and `npx playwright test --config deploy/e2e/playwright.config.ts`.

### M3. An eight-hour run would report that it was not run
**Where:** `scripts/load/Program.cs:164`

```csharp
notRun = new[] { "8-hour release endurance" },
```

**Failure:** the value is hard-coded. The eight-hour job in `endurance.yml` would upload results saying the eight-hour run did not happen. The two-hour run is never listed as missing either, even in a smoke result.

**Minimal fix:** derive `notRun` from `mode` and the completed duration.

### M4. Two branch-coverage targets are not met
**Where:** `scripts/coverage-gates.json:3-4`, `docs/specification/verification.md:39`

```json
"core": 89,
"csharpSdk": 80
```

**Failure:** the targets are 90% for domain, ordering, quality and request lifecycle, and 85% for SDK core and recovery. The recorded floors let CI pass below both. The gate itself works and labels these as shortfalls, so this is an open acceptance gap rather than a gate that measures nothing.

**Minimal fix:** add branch tests, starting with C# SDK recovery, then delete both shortfalls. Otherwise, record an explicit release waiver.

## Low

### L1. The Compose smoke never proves the BFF reaches the gateway
**Where:** `scripts/compose-smoke.mjs:137`, `deploy/compose.yaml:88`

```js
await step('start the bff and benchmark profiles', () => stack.up(['bff', 'benchmark']));
```
```yaml
test: ['CMD', 'bash', '/usr/local/bin/probe.sh', '/health/live']
```

**Failure:** `/health/live` returns 200 whenever the process runs. With a wrong `Bff__Gateways__0__BaseAddress`, the smoke still passes.

**Minimal fix:** after startup, poll the BFF's `/health/ready` and assert that the body reports `primary` as `connected`. Checking the status code isn't enough, because an unreachable gateway doesn't fail that endpoint.

### L2. Linux results omit the processor
**Where:** `scripts/load/Program.cs:141`

```csharp
processor = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
```

**Failure:** this is a Windows variable, so results from the Ubuntu runners record `null`. `verification.md:3` requires the machine to be recorded.

**Minimal fix:** on Linux, read `model name` from `/proc/cpuinfo`.

### L3. The tool manifest has a duplicate key
**Where:** `dotnet-tools.json:10` and `:15`

```json
"coverlet.console": {
```

**Failure:** the same key appears twice with identical content. If someone updates only the first entry, a last-key-wins parser keeps the old version. I didn't check how `dotnet tool restore` handles it. `dotnet-coverage` is also listed, but `coverage.mjs` doesn't use it.

**Minimal fix:** delete the duplicate, and remove `dotnet-coverage` if nothing else needs it.

### L4. The specification says no benchmarks have run
**Where:** `docs/specification/verification.md:3`

```text
All figures are acceptance targets. No benchmarks have run.
```

**Failure:** M9 has committed benchmark results that miss these targets. A reader of the specification would conclude that performance is unmeasured rather than failing. This file isn't in pending task T-107's file list, so that task may not correct it.

**Minimal fix:** replace the sentence with a link to the M9 performance evidence.

**M9 exit verdict: NOT READY** — history loses 67–74% of reports at the supported sustained rate (C1), one uncertain event leaves later history "unknown" until restart (H1), and the latency and endurance exits are unmet (H2, H3).
