# M8 exit record

The Vue application over the three synthetic sources: live comparison, history, requests, source and connection recovery,
standalone restarts and a burst with a slow consumer. All data is invented.

## Environment

Local Windows 11 Pro 10.0.26300 x64 on 2026-12-25, commit `b982939` plus documentation changes only. Node 24.21.0. The .NET
SDK is pinned by `global.json` (10.0.405, `latestFeature`). The exact SDK and Edge versions of this run were not recorded.
Browser tests used the installed Microsoft Edge.

## Verification run

From the repository root, on already installed npm dependencies:

```sh
dotnet build Moav.slnx -c Release
dotnet test --solution Moav.slnx -c Release
dotnet test --project tests/<name>/<name>.csproj -c Release --no-build
dotnet format Moav.slnx --verify-no-changes
npm run lint
npm run format:check
npm test
npm run test:e2e --workspace @moav/demo
npm run test:e2e --workspace @moav/demo -- w7.spec.ts --headed
```

| Check | Result |
| --- | --- |
| Solution build | 0 warnings, 0 errors |
| .NET, solution run | 2,408 total: 2,404 passed, 0 failed, 4 skipped |
| Format, lint, Prettier | Clean |
| Vitest | 980 passed, 0 failed, 1 skipped. 2 root Node tests passed |
| Playwright | 30 passed, 0 failed, 0 skipped, four workers |
| Workflow 7 alone, headed | 1 passed |

Per-suite counts are in the [M8 verification table](requirements.md#m8-verification).

**One intermittent failure.** `Moav.AppHost.Tests` ran six times: twice in a solution run and four times alone. One of
the solo runs failed `One_trace_spans_the_bff_and_the_gateway_and_bff_logs_carry_no_payload` at
[DistributedTests.cs line 103](../../tests/Moav.AppHost.Tests/DistributedTests.cs): a BFF log line contained the text of
a reading value. The other five runs passed. The cause was not established. A value of a few digits can also occur inside
a timestamp or duration, which would be a false match, but a payload in the log has not been ruled out. The test and the
BFF were not changed. **Treat this as open.**

## Workflows

The [seven workflows](../specification/verification.md#seven-acceptance-workflows) each passed as a browser test against
a real gateway. The committed pictures were taken by earlier runs of the same suite. This run did not replace them.

| # | Workflow | Spec or test | Pictures |
| --- | --- | --- | --- |
| 1 | Discover, snapshot, live, release | [w1](../../apps/demo/e2e/workflows/w1.spec.ts) | [live](m8-screenshots/w1-live-three-sources.png) |
| 2 | Compare, zoom, report, export | [w2](../../apps/demo/e2e/workflows/w2.spec.ts) | [buckets](m8-screenshots/w2-history-buckets.png), [report](m8-screenshots/w2-history-raw-report.png) |
| 3 | Repeated, invalid, late | [w3](../../apps/demo/e2e/workflows/w3.spec.ts) | [diagnostics](m8-screenshots/w3-sources-diagnostics.png), [quality](m8-screenshots/w3-history-quality.png) |
| 4 | Requests and endings | [w4](../../apps/demo/e2e/workflows/w4.spec.ts) | [running](m8-screenshots/w4-request-running.png), [endings](m8-screenshots/w4-request-endings.png) |
| 5 | Source loss, connection loss | [w5](../../apps/demo/e2e/workflows/w5.spec.ts) | [source](m8-screenshots/w5-source-interrupted.png), [connection](m8-screenshots/w5-connection-lost.png), [timeline](m8-screenshots/w5-recovery-timeline.png) |
| 6 | Standalone restarts | [w6](../../apps/demo/e2e/workflows/w6.spec.ts) | [A](m8-screenshots/w6-standalone-uav-a.png), [B](m8-screenshots/w6-standalone-uav-b.png), [station](m8-screenshots/w6-standalone-station.png) |
| 7 | Burst and slow consumer | [w7](../../apps/demo/e2e/workflows/w7.spec.ts) | [live](m8-screenshots/w7-live-during-burst.png), [telemetry](m8-screenshots/w7-burst-telemetry.png) |

The shared-BFF part of workflow 7 is covered only for independent downstream cancellation, by
[BffWalkthroughTests](../../tests/Moav.Examples.Bff.Tests/M7/BffWalkthroughTests.cs) in the .NET run. Saturating one
consumer of the BFF was not demonstrated.

The [dark theme](m8-screenshots/dark-live.png), [dark Sources](m8-screenshots/dark-sources.png) and
[narrow layout](m8-screenshots/narrow-live.png) pictures go with the accessibility and responsive specs.

## Runbook commands

The [runbook](../../apps/demo/README.md#live-demo-runbook) commands were tried once. Another process, not started by this
task, held port 5080, so the gateway command **as written did not start**. It failed with `address already in use`. The
process was left running.

| Command | Outcome |
| --- | --- |
| `npm ci` | Not run: the session did not permit it |
| Build `@moav/client` and `@moav/demo` | Passed |
| `npm run preview --workspace @moav/demo` | Listened on 4173. No page was loaded from it |
| `Demo` gateway as written | Failed, port 5080 in use |
| `Demo` gateway with `--urls=http://127.0.0.1:5081` added | Listened, provider `demo.combined` ready |
| Three standalone commands with the same `--urls` | Each listened and reported its provider ready: `demo-a-sim-r1`, `demo-b-r1`, `demo-station-r1` |
| BFF as written | Started on 5090. It connected to the other process on 5080, so this run says nothing about the demo |
| BFF with its gateway set to 5081 | Connected, and went stale then live again at each of the three restarts. It logged 11 `HISTORY_UNAVAILABLE` collection warnings at the start, then no more |

The application was not pointed at port 5081, because setting `MOAV_GATEWAY_URL` for that command was not permitted. The
application was exercised against a gateway only by Playwright.

## Gate findings

The M8 UI review found one high, four medium and ten low defects. All fifteen were fixed with regression tests and the
fixes were approved on review. For five of them (H1, M4, L1, L8, L10) the new tests were not seen to fail on their own
assertions before the fix. The backend review's five findings were all rejected on verification.

## Not run

- `node scripts/m8-walkthrough.mjs`, the headless walkthrough with two BFF consumers and standalone restarts. The session
  did not permit it, and no earlier run of it is recorded here.
- The manual clicks of the runbook, including stopping the preview server for workflow 5 and the BFF pages in a browser.
- `dotnet run --project src/Moav.AppHost`. Its distributed tests run with the demo resource off.
- The PowerShell port command in the troubleshooting table.
- CI. The results of GitHub Actions for the M8 changes were not checked. [ci.yml](../../.github/workflows/ci.yml) does
  not run the Playwright suite or the headless walkthrough at all.
- Node 20, Linux, Compose, benchmarks and endurance.

## Limits

- The AppHost fixes `Provider:Type` to `SyntheticUavA` and leaves history off, so the one-command start cannot show the
  seven workflows.
- A backfill is recorded in the timeline only while Live or Sources is open. An outage seen from History or Operations
  records the disconnect and reconnect only.
- History can show "Coverage unknown" for an interval the recorder cannot yet confirm.
- Workflow 7 has no manual form. A slow consumer exists only in its test.
- The browser tests simulate connection loss with a TCP proxy and slow consumption by stalling it.
