# @moav/demo

Vue reference application for the Moav gateway (roadmap M1). Vue 3, Vite, TypeScript, Vuetify 3 and Pinia. It reaches
the gateway only through the workspace package `@moav/client`. It discovers sources, entities and numeric signals
(`int32`, `int64`, `uint32`, `uint64`, `float64`) from the catalog and shows live values of the selected stream with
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

## Behaviour

- One shared `CommunicationClient` lives in the Pinia store (`src/stores/moav.ts`). It is created on start-up and
  disposed on `pagehide`.
- The live panel subscribes to the selected stream with a snapshot. It releases the subscription when the selection
  changes or the panel unmounts.
- Timestamps are shown exactly as the SDK delivers them. A local-time rendering appears next to them.
- A `DeliveryGap` shows "Delivery gap …, resubscribing" and subscribes once more. A repeated gap, or any other
  subscription error, is shown with a Resubscribe button.
- The connection chip shows `connecting`, `connected`, `interrupted` (the SDK is reconnecting; M1 subscriptions are not
  recovered) or `disconnected`. Subscription errors update it at once. The SDK has no connection-state event, so the
  store also reads `connectionState` every 500 ms. After a reconnect the store revalidates the catalog and subscribes
  again.

## Checks

```sh
npm test --workspace @moav/demo       # unit tests (Vitest, SDK mocked at the module boundary) and source rules
npm run build --workspace @moav/demo  # vue-tsc type check and vite build (build @moav/client first)
npm run test:e2e --workspace @moav/demo
```

`test/source-rules.test.ts` fails when anything under `src/` uses `fetch`, `XMLHttpRequest`, `EventSource`, `WebSocket`
or `@microsoft/signalr` directly, or hardcodes an identity from the shared fixture catalog.

`test:e2e` builds `@moav/client` and the application. Playwright then starts the real gateway (`dotnet run`, synthetic
provider A, ephemeral loopback port) and `vite preview` proxying to it. It checks three things:

- the `a.level` descriptor's display name and unit from `GET /api/v1/catalog` appear in the signal select;
- live values update with the matching provider, entity and signal IDs;
- killing the gateway shows `interrupted` or `disconnected` within 15 s.

Set `MOAV_E2E_SERVER=dev` to run the same test against the Vite dev server instead of `vite preview`. The test kills
the process trees it started. It needs the .NET SDK and uses the installed Microsoft Edge
(`channel: 'msedge'`), so no Playwright browser download is needed.
