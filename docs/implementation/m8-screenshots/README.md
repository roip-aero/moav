# M8 screenshots

Taken by the Playwright suite of `apps/demo` in Microsoft Edge against the real gateway, with invented synthetic data.
Each picture shows the page at the named step of its workflow (`docs/implementation/requirements.md`, APP-02).

| Workflow | Picture | Shows |
| --- | --- | --- |
| 1 | [w1-live-three-sources.png](w1-live-three-sources.png) | One signal of each of three sources on one chart, and a live report |
| 2 | [w2-history-buckets.png](w2-history-buckets.png) | Two sources over one interval on one scale, with a range selected to zoom into |
| 2 | [w2-history-raw-report.png](w2-history-raw-report.png) | Single observations and the original report one of them came from |
| 3 | [w3-sources-diagnostics.png](w3-sources-diagnostics.png) | Counts of repeated, late and malformed reports, by source and by gateway |
| 3 | [w3-history-quality.png](w3-history-quality.png) | Raw history with the flags of each observation |
| 4 | [w4-request-running.png](w4-request-running.png) | A durably accepted request in progress |
| 4 | [w4-request-endings.png](w4-request-endings.png) | Success, cancellation, timeout, invalid output and a refused submission |
| 5 | [w5-source-interrupted.png](w5-source-interrupted.png) | One source lost while the others go on |
| 5 | [w5-connection-lost.png](w5-connection-lost.png) | The client connection lost; the last values stay |
| 5 | [w5-recovery-timeline.png](w5-recovery-timeline.png) | The gap, both reconnects and the backfill after them |
| 6 | [w6-standalone-uav-a.png](w6-standalone-uav-a.png) | The same page after a restart with source A alone |
| 6 | [w6-standalone-uav-b.png](w6-standalone-uav-b.png) | The same page after a restart with source B alone |
| 6 | [w6-standalone-station.png](w6-standalone-station.png) | The same page after a restart with the station alone |
| 7 | [w7-live-during-burst.png](w7-live-during-burst.png) | Every stream live during a burst while another consumer is stalled |
| 7 | [w7-burst-telemetry.png](w7-burst-telemetry.png) | What the burst added to the counts, after recovery |
| Dark theme | [dark-live.png](dark-live.png) | The Live workspace |
| Dark theme | [dark-sources.png](dark-sources.png) | The Sources workspace with one source interrupted |
| 390 px wide | [narrow-live.png](narrow-live.png) | The Live workspace on a phone |

`W5` and the dark Sources picture show errors on purpose: they are what the workflow provokes. So are the refusal and
the invalid output of `w4-request-endings.png`.

## Take them again

Set `MOAV_SCREENSHOTS=1` and run `npm run test:e2e --workspace @moav/demo`. Without the variable the suite saves the
same pictures only in `apps/demo/test-results/`, which git ignores. `apps/demo/test/screenshots.test.ts` checks that
every workflow has a picture, that each is listed here, and the size limits (300 KB each, 4 MB together).
