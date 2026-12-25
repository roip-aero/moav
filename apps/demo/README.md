# @moav/demo

Vue reference application for the Moav gateway. Vue 3, Vite, TypeScript, Vuetify 3 and Pinia. It reaches the gateway only
through the workspace package `@moav/client` and discovers sources, entities, signals, reports and operations from the
catalog. It has four workspaces: **Live**, **History**, **Operations** and **Sources**. All data is invented.

## Live demo runbook

The script below shows the [seven acceptance workflows](../../docs/specification/verification.md#seven-acceptance-workflows).
The [M8 exit record](../../docs/implementation/m8-evidence.md) says which parts were run, and how. The numbered manual
clicks were written from the application and its browser tests. They were not rehearsed by hand.

### Prerequisites

- .NET SDK 10.0.405 or a later 10.0 release, Node.js 24 and npm. See the
  [tested versions](../../docs/development.md#tested-prerequisites).
- Microsoft Edge, for the browser tests (workflow 7).
- Ports 5080 (gateway), 4173 (application) and 5090 (BFF, optional) free on loopback.
- Registry access for the first `npm ci` and NuGet restore.

### Start

Run all commands from the repository root. They are the same in PowerShell and a POSIX shell. Once, after a clean checkout:

```sh
npm ci
npm run build --workspace @moav/client
npm run build --workspace @moav/demo
```

Terminal 1, the gateway with all three sources and history:

```sh
dotnet run --project src/Moav.Gateway -c Release -- --Provider:Type=Demo --Provider:Seed=17 --Provider:IntervalMs=200 --History:Enabled=true
```

Terminal 2, the application:

```sh
npm run preview --workspace @moav/demo
```

Open <http://127.0.0.1:4173>. The header should show `connected` and `healthy · 3/3 sources`. Use `vite preview` for the
demo, not the dev server: workflow 5 stops and restarts it, and the dev server would reload the page.

History and requests are kept in `src/Moav.Gateway/moav-history.sqlite` and `src/Moav.Gateway/requests.db`. For an empty
start, stop the gateway and delete those files with their `-wal` and `-shm` companions.

**One command instead of two.** `dotnet run --project src/Moav.AppHost` starts the gateway and the dev server under
Aspire. It runs source A only, with history off, so it cannot show this script.

### 1. Discover, subscribe, release

1. Open **Live**. Under **Discover** there are three sources: Synthetic UAV A, Synthetic UAV B and Synthetic ground
   station. Type `queue` in **Search the catalog** to filter to one, then clear it.
2. Tick **Sample level** (A), **Review score** (B) and **Queue depth** (station). Subscribe the report `a.overview`.
3. Say: all three are in `count`, so they share one chart. Values, receipt times and sequence numbers advance. Each row
   shows unit, validity and freshness.
4. Click **Remove all**.

Expected: three series and a live report card, then an empty view with every box unticked.
Picture: [three sources live](../../docs/implementation/m8-screenshots/w1-live-three-sources.png).

To show a snapshot on its own, first pause A under **Sources**, then tick its signal. The last value appears, marked as a
snapshot. Resume A afterwards.

### 2. Compare history, zoom, open the report, export

Let the gateway record for at least 30 seconds first.

1. Open **History**. Under **Streams** pick Sample level (A) and Review score (B). Click **1 min**.
2. Set **Mode** to **Numeric buckets** and click **Run query**. Two charts share one scale.
3. Click a filled bucket, Shift+click a later one, then **Zoom to raw observations**.
4. On a B row click **Open**. The original report shows its payload, schema version and the signals taken from it.
5. Click **Export**. A ZIP downloads with a manifest, the coverage and the observations.

Pictures: [buckets](../../docs/implementation/m8-screenshots/w2-history-buckets.png),
[raw rows and report](../../docs/implementation/m8-screenshots/w2-history-raw-report.png).

### 3. Repeated, late and invalid observations

1. Open **Sources**. On the Synthetic UAV A card choose a `scenario` and click **Run scenario**, in turn:
   `out-of-range`, `duplicate`, `late`, `malformed`. Wait a few seconds after each.
2. Point out A's **Produced by the source** counts (duplicate, delayed, malformed), and **Classified by the gateway**
   (Duplicates, Out of order, Rejected). B's counts stay at zero.
3. Run `duplicate` again, open **Live** and tick Sample level. The current value advances and is not flagged as a
   duplicate: only eligible observations become current.
4. Back on **Sources**, run `normal`.
5. Open **History**, pick Sample level, **5 min**, **Raw observations**, **Run query**. All observations are there with
   their flags. Set **Duplicate observations** or **Late (out of order) observations** to **Only** or **Hide**, or
   **Quality policy** to **Valid measurements only**, and run the query again.

Pictures: [diagnostics](../../docs/implementation/m8-screenshots/w3-sources-diagnostics.png),
[history quality](../../docs/implementation/m8-screenshots/w3-history-quality.png).

### 4. Requests and each way they end

Open **Operations**.

| Do this | Audience sees |
| --- | --- |
| Pick `a.run-steps`. Enter `{"steps": 999, "stepMs": 200}` | `/steps violates maximum`; **Submit request** is disabled |
| Enter `{"steps": 4, "stepMs": 400}` and submit | Accepted with a request ID, progress, event log, `succeeded` |
| Enter `{"steps": 20, "stepMs": 1000}`, submit, then **Cancel request** | `cancelled` |
| Put `500` in the timeout field and submit again | `timedOut` |
| Clear the timeout. Pick `a.invalid-output` and submit | `invalidOutput` with `PROVIDER_OUTPUT_INVALID` |
| On **Sources** run B's `interrupted` scenario. Back here pick `b.sim.pause` and submit | The gateway refuses it: `rejected` |

Run B's `normal` scenario before going on.
Pictures: [running](../../docs/implementation/m8-screenshots/w4-request-running.png),
[endings](../../docs/implementation/m8-screenshots/w4-request-endings.png).

### 5. Lose a source, then the connection

**Source interruption.**

1. On **Sources** run B's `interrupted` scenario. B shows `Interrupted` and a banner names it. A and the station stay
   `Active` and their last observation times advance.
2. Run B's `normal` scenario. B is `Active` again, and the **Connection timeline** records an explicit gap.

Picture: [source interrupted](../../docs/implementation/m8-screenshots/w5-source-interrupted.png).

**Connection loss and recovery.**

1. On **Operations** submit `a.run-steps` with `{"steps": 20, "stepMs": 600}`.
2. Open **Live** and tick the three comparable signals.
3. Press Ctrl+C in terminal 2. The page stays. It reports the lost connection, keeps the last values and marks the
   streams `interrupted`. **Do not reload the page.**
4. Wait about 15 seconds, so the request ends unseen. Run `npm run preview --workspace @moav/demo` again.
5. The page reconnects on its own, which can take up to 30 seconds. The streams return to `live`.
6. On **Operations** the request shows `succeeded` with `"completedSteps": 20`, as the gateway recorded it.
7. On **Sources** the timeline lists disconnect, reconnect and backfill entries. Backfills are recorded only for streams
   that Live or Sources was subscribed to.

The browser test cuts a TCP proxy instead of stopping the preview server.
Pictures: [connection lost](../../docs/implementation/m8-screenshots/w5-connection-lost.png),
[recovery timeline](../../docs/implementation/m8-screenshots/w5-recovery-timeline.png).

### 6. Standalone restarts

Keep the page open on **Live**. In terminal 1 press Ctrl+C, then start one source. After each start show that the
catalog, the source count (`healthy · 1/1 sources`) and the operations changed, that the other sources' streams are gone,
and that a signal of this source goes live. Stop with Ctrl+C before the next one.

```sh
dotnet run --project src/Moav.Gateway -c Release -- --Provider:Type=SyntheticUavA --Provider:Dataset=Simulation --Provider:Seed=17 --Provider:IntervalMs=200 --History:Enabled=true
```

```sh
dotnet run --project src/Moav.Gateway -c Release -- --Provider:Type=SyntheticUavB --Provider:Seed=17 --Provider:IntervalMs=200 --History:Enabled=true
```

```sh
dotnet run --project src/Moav.Gateway -c Release -- --Provider:Type=GroundStation --Provider:Seed=17 --Provider:IntervalMs=200 --History:Enabled=true
```

Without `--Provider:Dataset=Simulation`, A serves its fixture and offers no operations. When done, start the `Demo`
command again.

Pictures: [A](../../docs/implementation/m8-screenshots/w6-standalone-uav-a.png),
[B](../../docs/implementation/m8-screenshots/w6-standalone-uav-b.png),
[station](../../docs/implementation/m8-screenshots/w6-standalone-station.png).

### 7. A burst and a slow consumer

A person cannot stall a consumer by hand, so this one runs as a browser test with its own gateway and ports. The demo can
stay up.

```sh
npm run test:e2e --workspace @moav/demo -- w7.spec.ts --headed
```

The audience sees an Edge window. A bursts while a second consumer stops reading. The page stays responsive and complete.
The slow consumer is told how much it lost and subscribes again, and the Sources counts show the burst.
Pictures: [during the burst](../../docs/implementation/m8-screenshots/w7-live-during-burst.png),
[telemetry](../../docs/implementation/m8-screenshots/w7-burst-telemetry.png).

By hand you can show the burst without the slow consumer: on A run the `burst` scenario, and **Set speed** to `20`.
Restore with speed `1` and scenario `normal`.

### Optional: the reference BFF

With the `Demo` gateway of terminal 1 running, in terminal 3:

```sh
dotnet run --project examples/Moav.Examples.Bff -c Release
```

1. Open <http://127.0.0.1:5090/api/status>. The upstream is live.
2. Open <http://127.0.0.1:5090/api/gateways/primary/streams> and copy one `stream` ID.
3. Open `http://127.0.0.1:5090/api/gateways/primary/live?stream=<ID>` in two tabs. Close one; the other keeps receiving.
4. Open <http://127.0.0.1:5090/api/collection> for the coverage of the BFF's own records.

Stop it with Ctrl+C. See the [BFF README](../../examples/Moav.Examples.Bff/README.md).

### Troubleshooting

| Symptom | Cause and remedy |
| --- | --- |
| `Failed to bind to address http://127.0.0.1:5080: address already in use` | Another gateway holds the port. Stop it (PowerShell: `Get-NetTCPConnection -State Listen -LocalPort 5080` shows the process). Do not carry on: the application and BFF would talk to that other gateway. Or add `--urls=http://127.0.0.1:5081` to the gateway, set `MOAV_GATEWAY_URL` before the preview, and give the BFF `--Bff:Gateways:0:Name=primary --Bff:Gateways:0:BaseAddress=http://127.0.0.1:5081/` |
| Page does not load, or shows an old build | Run the three setup commands again, then restart the preview |
| `connected` but no catalog, or `PROVIDER_UNAVAILABLE` | The gateway is still preparing. Wait; the application retries. `/health/ready` turns 200 |
| History says it is disabled | The gateway was started without `--History:Enabled=true` |
| History shows **Coverage unknown** | The recorder cannot yet confirm the whole interval, for example up to "now". Run the query again, or end the interval earlier |
| BFF logs `HISTORY_UNAVAILABLE` or `NOT_FOUND` | A few `HISTORY_UNAVAILABLE` lines at start-up are expected while history opens. `NOT_FOUND` was seen when the BFF reached a gateway other than the demo one |
| A source card shows no simulation controls | A was started without `--Provider:Dataset=Simulation` |
| Sources look stuck after a scenario | Run `normal` on that card |

## Run against a local gateway for development

From the repository root, in two terminals:

```sh
dotnet run --project src/Moav.Gateway
npm run build --workspace @moav/client && npm run dev --workspace @moav/demo
```

The first command starts the gateway with its launch profile: Development environment, synthetic provider A, on
`http://127.0.0.1:5080`.

Open <http://127.0.0.1:5173>. The Vite dev server (and `vite preview`) proxies `/api` and `/hubs` (WebSocket included)
to the gateway, so the browser talks only to its own origin and the gateway needs no CORS. Set `MOAV_GATEWAY_URL` to
proxy to another gateway, for example `MOAV_GATEWAY_URL=http://127.0.0.1:5081 npm run dev --workspace @moav/demo`.

The application uses `window.location.origin` as the gateway base URL. `VITE_MOAV_BASE_URL` overrides it at build time,
but then the gateway must accept the page's origin.

## Structure

- A workspace is a folder `src/features/<id>/` whose `index.ts` default-exports `{ id, title, order, icon, component }`
  (`src/shell/registry.ts`). The folder is found through `import.meta.glob`; adding one needs no change elsewhere.
  Duplicate ids are rejected. The address is `#/<id>`.
- `src/stores/session.ts` owns the one `CommunicationClient`, the connection state, the catalog, system health and a
  session `epoch` that changes on every reconnect. A feature store releases and restores what it owns with
  `session.extend(...)`.
- `src/stores/investigation.ts` carries selected streams, a `[from, to)` interval, an observation reference and the
  target workspace from one workspace to another. Streams missing from a new catalog revision are dropped.
- `src/components/` holds the shared empty, loading, error and degraded states, the page header, cards, timestamps and
  the field view of JSON values. `src/tokens.ts` holds the type scale, spacing and both themes; a component never
  contains a literal colour. `src/format.ts` is the one place that formats times, counts, durations and sizes.
- The theme follows `prefers-color-scheme` until the user overrides it; the override is stored per deployment and
  adapter. The navigation is a drawer below 960 px.

## Behaviour

- The shared client is created on start-up and disposed on `pagehide`. When the browser restores the page from its
  back/forward cache (`pageshow` with `persisted`), the session waits for that teardown, then creates a new client and
  the live view subscribes the selected streams again.
- Live subscribes to the selected streams with a snapshot. It releases a subscription when its selection is removed or
  the workspace is left.
- Timestamps are shown in UTC, cut to milliseconds. The exact text and the local time are in the tooltip. Values are shown
  as exact text: 64-bit integers and decimals are decimal strings and are never converted to `number`.
- When a subscription ends (interruption, delivery gap, failure), the last value stays visible but is marked stale.
- The connection chip shows `connecting`, `connected`, `interrupted` (the SDK is reconnecting) or `disconnected`. A
  catalog counts as current only when it was requested and received while connected, on the current connection. After
  every successful connect the store revalidates the catalog and reconciles the selection, and only then subscribes
  again, so new values never show outdated metadata.
- A selected stream that the new catalog no longer offers is released and the page says so. A new stream is never derived
  from what remains of the selection.

## Checks

```sh
npm test --workspace @moav/demo       # builds @moav/client, then unit tests (SDK mocked at the module boundary)
npm run build --workspace @moav/demo  # vue-tsc type check and vite build (build @moav/client first)
npm run test:e2e --workspace @moav/demo
```

`test/source-rules.test.ts` fails when anything under `src/` uses `fetch`, `XMLHttpRequest`, `EventSource`, `WebSocket`
or `@microsoft/signalr` directly, hardcodes an identity from the shared fixture catalog or any `synthetic/*/catalog.json`,
or when a component contains a literal colour. `test/screenshots.test.ts` checks the committed screenshots.

`test:e2e` builds `@moav/client` and the application, and the gateway once (`e2e/support/global-setup.ts`). For each test,
`e2e/support` starts the real gateway (`dotnet run --no-build`, ephemeral loopback port, `Provider__Type=Demo` unless the test asks otherwise, history enabled with
temporary databases), a TCP proxy that the test can cut and restore, and `vite preview` proxying through it. The
gateway can be restarted on the same port. Processes and temporary files are removed after the test. Every
test has its own ports and storage, so four files run side by side; `npm run test:e2e --workspace @moav/demo -- --workers=1` runs them one by one.

- `e2e/workflows/w1.spec.ts` to `w7.spec.ts`: the seven acceptance workflows. They also fail on an unexpected browser
  console error.
- `e2e/features/`: the specs of each workspace. `states.spec.ts`: their empty, loading, error and degraded states.
- `responsive.spec.ts`: no sideways page scroll at 390, 768 and 1440 px. `accessibility.spec.ts`: axe on every workspace
  in both themes, announcements, and a request submitted and cancelled with the keyboard alone.

The workflows save screenshots in `test-results/`. With `MOAV_SCREENSHOTS=1` they also write them to
`docs/implementation/m8-screenshots/`.

Set `MOAV_E2E_SERVER=dev` to run the same tests against the Vite dev server instead of `vite preview`. The tests need
the .NET SDK and use the installed Microsoft Edge
(`channel: 'msedge'`), so no Playwright browser download is needed.
