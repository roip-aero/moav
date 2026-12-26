# M9 exit record

Hardening and release checks: telemetry, configuration limits, Compose, Aspire distributed tests, coverage gates,
benchmarks, endurance and process-kill recovery. All data is invented.

**M9 is not fully met and V1 is not ready for release.** The [eight-hour release run failed](performance/README.md) one
latency target and was not repeated after the fix, several checks were not observed on the final revision, and some
requirements stay partial. See [what remains](#what-remains-before-v1).

## Environment

Local Windows 11 Pro 10.0.26300 x64 on 2026-12-26, commit `921522c` plus documentation changes only. Node 24.21.0. The
.NET SDK is pinned by `global.json` (10.0.405, `latestFeature`); the exact resolved version was not recorded.

## Verification run

| Command | Result |
| --- | --- |
| `dotnet build Moav.slnx -c Release` | 0 warnings, 0 errors |
| `dotnet test --solution Moav.slnx -c Release` | 2,704 total: 2,700 passed, 0 failed, 4 skipped |
| `dotnet test --project <csproj> -c Release --no-build`, each project, three times | Same counts each time, no failures |
| `npm test`, three times | Same counts each time, no failures |
| `dotnet format Moav.slnx --verify-no-changes` | Clean |
| `npm run lint`, `npm run format:check` | Clean |
| `npm run build` | Passed, with a Vite warning about a chunk over 500 kB |
| `node scripts/coverage.mjs --self-test`, `node scripts/coverage.mjs` | Passed, all four groups met |
| `node scripts/compose-check.mjs --self-test`, `node scripts/compose-check.mjs` | Passed |
| `npm run test:e2e --workspace @moav/demo` | 32 passed, one run, four workers |
| Load harness `--smoke` | Passed with findings, see [performance](performance/README.md#short-check-on-the-final-revision) |

Per-suite counts are in the [M9 verification table](../../requirements.md#m9-verification).

### Branch coverage

Generated code is excluded. Each group gates at its target; [`coverage-gates.json`](../../../../scripts/coverage-gates.json)
records no shortfall.

| Group | Measured | Target |
| --- | --- | --- |
| Domain, ordering, quality and request lifecycle | 92.72% (1,083 of 1,168) | 90% |
| C# SDK core and recovery | 88.10% (2,089 of 2,371) | 85% |
| TypeScript SDK core and recovery | 86.63% (2,255 of 2,603) | 85% |
| Application services | 87.78% (1,243 of 1,416) | 80% |

## Seven acceptance workflows

The [seven workflows](../../../specification/verification.md#seven-acceptance-workflows), each run as a browser test
against a real gateway in the run above.

| # | Workflow | Named test | Observed |
| --- | --- | --- | --- |
| 1 | Discover, snapshot, live, release | [`W1 discovers three sources, shows snapshot and live values, and releases every interest`](../../../../apps/demo/e2e/workflows/w1.spec.ts) | Passed |
| 2 | Compare, zoom, report, export | [`W2 compares two sources over an interval, zooms to raw, opens a report and exports with coverage`](../../../../apps/demo/e2e/workflows/w2.spec.ts) | Passed |
| 3 | Repeated, invalid, late | [`W3 shows repeated, invalid and late observations apart from the eligible ones`](../../../../apps/demo/e2e/workflows/w3.spec.ts) | Passed |
| 4 | Requests and endings | [`W4 validates, submits and follows a request to each kind of ending`](../../../../apps/demo/e2e/workflows/w4.spec.ts) | Passed |
| 5 | Source loss, connection loss | [`W5 recovers from a lost source and from a lost connection, each on its own`](../../../../apps/demo/e2e/workflows/w5.spec.ts) | Passed |
| 6 | Standalone restarts | [`W6 follows the gateway through every standalone provider in one page load`](../../../../apps/demo/e2e/workflows/w6.spec.ts) | Passed |
| 7 | Burst and slow consumer | [`W7 keeps the UI responsive and without gaps while a slow consumer falls behind in a burst`](../../../../apps/demo/e2e/workflows/w7.spec.ts) | Passed |
| 7 | The same through a shared BFF | See below | **Open in part** |

For the BFF part of workflow 7, independent downstream cancellation passed in
[`Two_consumers_over_three_sources_survive_an_interruption_and_each_other_leaving`](../../../../tests/Moav.Examples.Bff.Tests/M7/BffWalkthroughTests.cs),
and a saturated consumer passed in
[`Blocked_consumer_is_closed_at_capacity_while_the_healthy_one_continues_in_order`](../../../../tests/Moav.Examples.Bff.Tests/Subscriptions/DeliveryTests.cs),
which uses a fake upstream. A saturated consumer of a BFF connected to a real gateway during a burst was **not
demonstrated**.

### ARC-01

Optional capabilities, isolation, independent hosting and generic JSON input.

| Behavior | Named test | Observed |
| --- | --- | --- |
| Optional capabilities are advertised only when present | [`A_read_only_provider_without_history_advertises_neither`](../../../../tests/Moav.Gateway.Tests/Telemetry/CapabilitiesTests.cs) | Passed |
| The BFF is optional in the AppHost | [`By_default_the_gateway_and_demo_run_without_the_bff`](../../../../tests/Moav.AppHost.Tests/AppModelTests.cs) | Passed |
| Isolation | [`Production_projects_follow_the_reference_rules`](../../../../tests/Moav.Architecture.Tests/DependencyTests.cs), [`Uav_b_is_independent_of_uav_a_and_the_generators`](../../../../tests/Moav.Architecture.Tests/IndependenceTests.cs) | Passed |
| Independent hosting | [W6](../../../../apps/demo/e2e/workflows/w6.spec.ts) | Passed |
| Generic JSON input | [W4](../../../../apps/demo/e2e/workflows/w4.spec.ts) | Passed |

## Clean-checkout release checks

| Check | State |
| --- | --- |
| Restore, build, test, pack and consume both SDKs from a fresh clone (`node scripts/verify-clean.mjs`) | **Not run** for this record: the session did not permit it |
| Aspire distributed tests | Passed in the three runs, with the demo resource off. `dotnet run --project src/Moav.AppHost` was not run |
| Compose build, start, restart and survival of history and a request (`node scripts/compose-smoke.mjs`) | Passed in an earlier run, before T-115 and T-116. Not repeated; output not kept |
| Served demo browser suite on Compose (`deploy/e2e`) | 6 of 6 passed in the same earlier period, before T-116 changed the demo's look. Not repeated |
| BFF and provider changes | Passed in the .NET and browser runs above |
| GitHub Actions | **Not checked.** [ci.yml](../../../../.github/workflows/ci.yml) defines the jobs, but no result for M9 was observed |
| Node 20, Linux | **Not run** locally. They are CI matrix entries only |

## Gate findings H2, H3, M4 and L4

| Finding | State |
| --- | --- |
| H2, latency targets | Commit latency and the other targets pass. The series query passes a two-hour run after T-115; [limits remain](performance/README.md#known-limits-of-the-query-results) |
| H3, endurance runs | Both durations ran. Two-hour: passed with findings after T-115; before it the series query missed in 12 of 24 windows. **Eight-hour: failed**, and not repeated after T-115 |
| M4, coverage | Closed: all four groups meet their targets |
| L4, specification statement | [Verification](../../../specification/verification.md) now links to the measurements |

## Intermittent failures

- M8 recorded one `Moav.AppHost.Tests` log test failing once in six runs. It passed in every run here.
- During the T-116 work, one solution run had two `Moav.Gateway.Tests` failures. The Gateway project then passed alone
  and a second solution run passed. The two test names were not captured. **Treat this as open.**
- A rare `ReconnectScansCommittedOccurrencesAndDisclosesLoss` failure was traced to a timing assumption in the test
  (T-117). It passed in every run here.

## What remains before V1

1. Repeat the eight-hour `--release` run on the current revision and pass it.
2. Run `verify-clean.mjs`, `compose-smoke.mjs` and the Compose browser suite on the release revision.
3. Observe a green CI run, which covers Linux and Node 20.
4. Implement `GET /api/v1/catalog/revisions/{revision}` and response compression from the [API](../../../specification/api.md), or change the specification.
5. Add public API compatibility checks. Only the OpenAPI and generated-type drift check exists.
6. Demonstrate a saturated BFF consumer against a real gateway, and show provider health through the BFF.
7. Exercise client reconnection and recovery during a long run.
8. Decide on the cold series query of about 2 s, the 3 minute startup on a full database, and the unmeasured
   effective-time and source-time aggregates.
9. Resolve or reproduce the unnamed Gateway failures above.

No package or image is published.
