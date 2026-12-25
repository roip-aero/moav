# @moav/demo

Vue reference application for the Moav gateway (roadmap M1). Vue 3, Vite, TypeScript, Vuetify 3 and Pinia. It reaches
the gateway only through the workspace package `@moav/client`. It discovers sources, entities and numeric signals
(`int32`, `uint32`, `int64`, `uint64`, `float32`, `float64`, `decimal`) from the catalog and shows live values of the selected stream with
their identity, timestamps, quality and unit. It also shows the real-time connection state.

## Run against a local gateway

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
- `src/components/` holds the shared empty, loading, error and degraded states. `src/tokens.ts` holds the type scale,
  spacing and both themes.
- The theme follows `prefers-color-scheme` until the user overrides it; the override is stored per deployment and
  adapter. The navigation is a drawer below 960 px.

## Behaviour

- The shared client is created on start-up and disposed on `pagehide`. When the browser restores the page from its
  back/forward cache (`pageshow` with `persisted`), the session waits for that teardown, then creates a new client and
  the live view subscribes the selected stream again.
- The live panel subscribes to the selected stream with a snapshot. It releases the subscription when the selection
  changes or the panel unmounts.
- Timestamps are shown exactly as the SDK delivers them. A local-time rendering appears next to them. Values are shown
  as exact text: 64-bit integers and decimals are decimal strings and are never converted to `number`.
- When a subscription ends (interruption, delivery gap, failure), the last value stays visible but is marked stale.
  Every new subscription clears it first, so nothing from a previous subscription or gateway session appears live; the
  new snapshot and batches fill it again.
- A `DeliveryGap`, whether reported on a live subscription or as the rejection of the subscribe call during
  initialization, shows "Delivery gap …, resubscribing" and subscribes once more with a snapshot. A repeated gap, or any other
  subscription error, is shown with a Resubscribe button.
- The connection chip shows `connecting`, `connected`, `interrupted` (the SDK is reconnecting; M1 subscriptions are not
  recovered) or `disconnected`. The store listens to `onConnectionStateChange` even without a selected stream. A catalog counts as current only when it was
  requested and received while connected, on the current connection. A lost connection, a failed attempt or a new
  attempt makes it outdated. A catalog loaded while connecting, reconnecting or disconnected (the start-up load, or
  Retry) is shown but never current. After every successful connect the store revalidates the catalog and reconciles the
  selection, and only then subscribes again, so new values never show outdated metadata. Responses to catalog requests
  from an earlier connection or client, or older than an already applied response, are ignored. If the revalidation fails, the panel shows the error with Retry and
  does not subscribe.
- Selection rule: after any revalidation, if the exact stream key that was chosen (provider, entity, signal) is not a
  numeric stream of the new catalog, for whatever reason (removed signal, entity or source, changed type, a report that
  became entity-scoped or unscoped), the signal selection is cleared, the stream is released and the panel says so. A
  new key is never derived from what remains of the selection; the user picks again. A sole source or entity is
  auto-selected only on the first catalog load.

## Checks

```sh
npm test --workspace @moav/demo       # builds @moav/client, then unit tests (SDK mocked at the module boundary)
npm run build --workspace @moav/demo  # vue-tsc type check and vite build (build @moav/client first)
npm run test:e2e --workspace @moav/demo
```

`test/source-rules.test.ts` fails when anything under `src/` uses `fetch`, `XMLHttpRequest`, `EventSource`, `WebSocket`
or `@microsoft/signalr` directly, or hardcodes an identity from the shared fixture catalog or any `synthetic/*/catalog.json`.

`test:e2e` builds `@moav/client` and the application. For each test, `e2e/support` starts the real gateway
(`dotnet run`, ephemeral loopback port, `Provider__Type=Demo` unless the test asks otherwise, history enabled with
temporary databases), a TCP proxy that the test can cut and restore, and `vite preview` proxying through it. The
gateway can be restarted on the same port. Processes and temporary files are removed after the test. Specs of a
workspace live in `e2e/features/`. The live specs run synthetic provider A:

- The published descriptor: the `a.level` display name and unit from `GET /api/v1/catalog` appear in the signal select,
  and live values update. At least two distinct finite numeric values and two distinct deliveries appear, always with
  the matching provider, entity and signal IDs and the unit.
- A changed descriptor: Playwright writes a revised synthetic catalog and launches a fresh gateway with
  `Provider__CatalogPath` pointing to it. The select shows the changed label, and live values from the gateway's hub keep updating
  with the changed unit. Then the test kills the gateway, and the connection chip must be visible with `interrupted` or
  `disconnected` within 15 s.

Set `MOAV_E2E_SERVER=dev` to run the same tests against the Vite dev server instead of `vite preview`. The tests need
the .NET SDK and use the installed Microsoft Edge
(`channel: 'msedge'`), so no Playwright browser download is needed.
