Implemented T-49 on `agent/T-49-m4-typescript-sdk`. All verification commands passed. Changes remain uncommitted.

### Acceptance criteria

| Criterion | Implementation |
|---|---|
| HIS-01, HIS-02, STO-02, API-01 | Added typed, validated history queries, pagination, aggregates, transitions, availability, parent lookup, recovery and streaming CSV/ZIP exports. Tested against the real Gateway without connecting a hub. |
| HIS-02 | Preserved fractional UTC timestamps, exact numeric representations, structured values and quality metadata. Added malformed-response and truncated-export tests. |
| SUB-01 | Added report subscriptions and full replacements on the existing connection, with acknowledgement ordering, atomic rejection, stale-revision filtering and discontinuity tracking. |
| REC-01, COV-01 | Added independent handle restoration, catalog refresh, removed-stream reporting, snapshot, LiveOnly and bounded HistoricalBackfill recovery. Controlled tests cover overlap, deduplication, checkpoints, lag, restart, reset, expiry, partial coverage and overflow. |
| REC-01 resource limits | Enforced four concurrent history reads per client, independent cancellation and disposal cleanup. Preserved the demo build and tests. |

### Verification

| Check | Result |
|---|---|
| Gateway Release build | Passed, zero warnings |
| Gateway tests | 178 passed |
| .NET format verification | Passed |
| npm lint and format check | Passed |
| TypeScript SDK tests | 542 passed |
| Demo tests | 59 passed |
| SDK and demo builds | Passed |
| OpenAPI drift check | Passed |

Changes are confined to `packages/client/src/**` and `packages/client/test/**`. No new projects or packages are required. `Moav.slnx` and `Directory.Packages.props` are untouched.

**Verification limitation:** Tests ran on Node 24. Node 20 compatibility was maintained in the public implementation but was not independently exercised on a Node 20 runtime.