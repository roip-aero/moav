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
| `Bff:MaxStreamsPerConsumer` | `100` | Streams one live request may select |

| Endpoint | Returns |
| --- | --- |
| `GET /api/status` | Upstream state per gateway |
| `GET /api/gateways/{name}/streams` | Streams discovered from the catalog |
| `GET /api/gateways/{name}/current?stream=` | Current transformed readings |
| `GET /api/gateways/{name}/live?stream=` | Server-sent `upstream` and `readings` events |
| `GET /api/records?gateway=&stream=&limit=` | Locally collected records |
| `GET /api/collection` | Coverage of the local records |

Collection needs recorded history on the gateway. It reads the recovery API, so records and the position that covers
them are committed together. A position that expired or belongs to other storage, or a recorder gap, leaves the
coverage `incomplete`. Records are never pruned: retention is the application's decision.
