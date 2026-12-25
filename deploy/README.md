# Compose

Synthetic data only, no authentication. Every port is published on 127.0.0.1.

```sh
docker compose -f deploy/compose.yaml up --build                       # gateway and demo
docker compose -f deploy/compose.yaml --profile bff up --build         # and the reference BFF
docker compose -f deploy/compose.yaml --profile benchmark up --build   # and a gateway with the benchmark source
docker compose -f deploy/compose.yaml down                             # add --volumes to delete the data
```

| Service | Address | Port variable | Volumes |
| --- | --- | --- | --- |
| demo | http://127.0.0.1:8080 | `MOAV_DEMO_PORT` | none |
| gateway | http://127.0.0.1:5080 | `MOAV_GATEWAY_PORT` | `history-data`, `requests-data` |
| bff | http://127.0.0.1:5090 | `MOAV_BFF_PORT` | `bff-data` |
| benchmark | http://127.0.0.1:5081 | `MOAV_BENCHMARK_PORT` | `benchmark-history-data`, `benchmark-requests-data` |

`MOAV_BENCHMARK_PROFILE` is `Sustained` (default) or `Peak`. The demo and the gateway accept only the host names
`localhost` and `127.0.0.1` from a browser. Telemetry is exported only if you add `OTEL_EXPORTER_OTLP_ENDPOINT` to a
service; no collector is part of the stack.

## Checks

| Command | Needs Docker | Checks |
| --- | --- | --- |
| `node scripts/compose-check.mjs [--self-test]` | no | Loopback ports, networks, users, health checks, volumes, build context |
| `node scripts/compose-smoke.mjs` | yes | Build, start, live value, restart, history and request survive, BFF connected to the gateway, cleanup |
| `node scripts/compose-smoke.mjs --self-test` | no | The smoke's BFF rule, and that CI runs these checks and `--release` endurance |
| `npx playwright test --config deploy/e2e/playwright.config.ts` | yes | The served demo: states, recovery, accessibility, page width |
| `npx playwright test --config deploy/e2e/playwright.local.config.ts` | no | The same specs against a local gateway. Says nothing about Compose |

The browser tests use the system Microsoft Edge; set `MOAV_E2E_CHANNEL` to use another installed browser.
