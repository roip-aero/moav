# Reference BFF

An application-owned ASP.NET Core backend over the public `Moav.Client` package. Its frontend needs nothing from Moav.

```bash
node scripts/m6-example-host.mjs            # gateway with recorded history on http://127.0.0.1:5080
dotnet run --project examples/Moav.Examples.Bff
```

The BFF listens on `http://127.0.0.1:5090` and accepts loopback host names only. It has no authentication.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Bff:Gateways:{n}:Name`, `:BaseAddress` | `primary`, `http://127.0.0.1:5080/` | One SDK client per entry |
| `Bff:DatabasePath` | `data/bff-records.db` | The application's own SQLite file |
| `Bff:CollectIntervalMs` | `1000` | Background collection period |
| `Bff:RetryDelayMs` | `500` | Reconnect and resubscribe delay |
| `Bff:ReconnectStallMs` | `35000` | How long an answering gateway may stay unreconnected before the connection is replaced |
| `Bff:MaxStreamsPerConsumer` | `100` | Streams one live request may select |

The Aspire AppHost can run it beside the gateway: `dotnet run --project src/Moav.AppHost -- --Bff:Enabled=true`. The
AppHost supplies the gateway address and enables recorded history. Traces, metrics and logs are exported when
`OTEL_EXPORTER_OTLP_ENDPOINT` is set.

| Endpoint | Returns |
| --- | --- |
| `GET /health/live` | `200` while the process runs |
| `GET /health/ready` | Own health (`503` when the database is unreadable) and, separately, each upstream as `connected`, `reconnecting` or `unavailable`. An unreachable gateway does not fail it |
| `GET /api/status` | Upstream state per gateway |
| `GET /api/gateways/{name}/streams` | Streams discovered from the catalog |
| `GET /api/gateways/{name}/current?stream=` | Current transformed readings |
| `GET /api/gateways/{name}/live?stream=` | Server-sent `upstream` and `readings` events |
| `GET /api/records?gateway=&stream=&limit=` | Locally collected records |
| `GET /api/collection` | Coverage of the local records |

Collection needs recorded history on the gateway. Each transaction saves the recovered records, recovery position,
receipt coverage boundary and any gaps together. Coverage stays `pending` while the recorder cannot confirm continuity.
The next poll retries that interval, even after a restart. A recorder gap, a checkpoint from an older database without
coverage evidence, or an expired or foreign position leaves coverage `incomplete`. The application keeps all records.
