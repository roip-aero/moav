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

### M4. Two branch-coverage targets are not met
**Where:** `scripts/coverage-gates.json:3-4`, `docs/specification/verification.md:39`

```json
"core": 89,
"csharpSdk": 80
```

**Failure:** the targets are 90% for domain, ordering, quality and request lifecycle, and 85% for SDK core and recovery. The recorded floors let CI pass below both. The gate itself works and labels these as shortfalls, so this is an open acceptance gap rather than a gate that measures nothing.

**Minimal fix:** add branch tests, starting with C# SDK recovery, then delete both shortfalls. Otherwise, record an explicit release waiver.

### L4. The specification says no benchmarks have run
**Where:** `docs/specification/verification.md:3`

```text
All figures are acceptance targets. No benchmarks have run.
```

**Failure:** M9 has committed benchmark results that miss these targets. A reader of the specification would conclude that performance is unmeasured rather than failing. This file isn't in pending task T-107's file list, so that task may not correct it.

**Minimal fix:** replace the sentence with a link to the M9 performance evidence.

