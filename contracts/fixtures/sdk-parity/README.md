# SDK parity fixtures

Invented, language-neutral data shared by the .NET and TypeScript tests. Each version lives in its own directory. Add a new directory for an incompatible change instead of editing an old one.

| File | Content |
| --- | --- |
| `v1/catalog.json` | Provider catalog: one entity-scoped report with int64, uint64, decimal, float64, string and timestamp signals |
| `v1/cases.json` | Accepted and rejected reports, typed reads, cache provenance and the bounded historical recovery scenario |
| `v1/wire.json` | `current/signals/query` and `current/reports/query` requests and the exact responses after the accepted reports |

`wire.json` is the gateway output for the reports in `cases.json` without a `rejection`, admitted in file order (rejected reports consume ingestion sequences too) at the fixed time `admittedAt`. The only substitution is the random gateway session ID, written as `gatewaySessionId`. `rig-2` never reports, so it is returned as unavailable.

Typed read outcomes:

- `value`, `null`, `absent`: the latest observation's availability. `lastValid` is the retained last valid value.
- `unavailable`: no observation was ever received.
- `typeMismatch`: the requested logical type differs from the descriptor. No coercion is allowed.
- `schemaMismatch`: the requested schema version differs from the report descriptor's.

`cacheProvenance` states what an SDK reports for a cached observation: `restored` means it carries `restoredFrom`, `recovered` means it came from historical recovery, and `stale` follows the connection.
