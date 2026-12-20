# a.overview fixture

Language-neutral, entirely invented fixture for the M1 vertical slice. It is consumed by xUnit (.NET) and Vitest (TypeScript).

| File | Content |
| --- | --- |
| `catalog.json` | Provider catalog for `demo.uav-a`: two entities (`unit-a`, `unit-a2`), report `a.overview`, four signals (two numeric, one boolean, one enum) and the report's Draft 2020-12 schema |
| `reports/valid-*.json` | Incoming reports that must validate and be admitted. Includes an explicit null (`readings.x`) and a report without source time |
| `reports/invalid-*.json` | Incoming reports that must be rejected atomically: wrong type, missing required field, unknown enum symbol |
| `expected/extractions.json` | Signal values extracted from each valid report, the invalid report list and the eight stream keys |

`readings.y` is present in the schema but no signal declares it, so it must never be extracted automatically.
Gateway core, SDKs and applications must discover these identities and never hardcode them.
