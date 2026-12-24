T-73 is implemented and left uncommitted, but **one of the five verify commands hasn't been run**: `node scripts/m6-bff-smoke.mjs --output artifacts/m6/bff-results.json`. Running `node` needs approval in this session and was refused through both Bash and PowerShell. The script passes lint and prettier and I read through it, but it has never executed, so please run it before merging.

| Check | Result |
| --- | --- |
| BFF build and gateway build (Release) | 0 warnings, 0 errors |
| `dotnet test`, BFF tests | 63/63 passed |
| `dotnet test`, architecture tests | 104/104 passed |
| `dotnet format --verify-no-changes`, both projects | clean |
| `npm run lint`, `npm run format:check` | clean |
| `npm test` | client 669 passed, 1 skipped; demo 59 passed |
| BFF smoke script | **not run** |

There was no `T-73-findings.md`, so there were no earlier blockers to fix.

**By acceptance criterion**
- **Host and lifecycle:** the library is now a runnable host with one SDK client per configured gateway. It connects in the background, so an unreachable gateway doesn't block start-up, and releases subscriptions and clients on shutdown. Streams come from the catalog, with no hardcoded IDs.
- **Downstream contracts:** the frontend gets the app's own types for readings, records, status and coverage. Tests check the value, unit, source time and quality mapping, and that no Moav types leak into those contracts.
- **Sharing:** two consumers over real Kestrel produce one upstream registration. Closing one leaves the other running, closing both removes it, and background collection carries on regardless.
- **Storage and recovery:** records, checkpoint and coverage gaps commit in one SQLite transaction. Tests cover a fault before commit, restart and overlap without duplicates, and expired, foreign or gapped history showing as `incomplete`. The expired and gap cases use a fake history source.
- **Interruption, tracing and logs:** during an outage consumers see `stale`, local reads still work, and interests come back after restart. A downstream `traceparent` reaches the gateway on current-value requests, and captured BFF logs contain none of the sampled decimal values. The BFF never submits operations, so there are no operation payloads to log.
- **Isolation:** the BFF references only `Moav.Client` and refuses to open a database that isn't its own. The smoke script is written for the two-consumer and outage checks.

**Design choices to check**
- The collector polls the recovery API instead of subscribing live, because live data has no position to checkpoint. It therefore needs history recording enabled on the gateway.
- Shared subscriptions carry no snapshot; each consumer gets its starting values from the current-value query. With snapshots, a consumer joining late could have opened a second upstream subscription.
- Local records are never pruned.

**Files changed**
- `examples/Moav.Examples.Bff/`: new `Downstream/`, `Hosting/` and `Records/` folders, `Program.cs`, `README.md`, and the project file
- `tests/Moav.Examples.Bff.Tests/`: new `Downstream/`, `Hosting/` and `Records/` tests, `Fakes/FakeHistory.cs`, and the project file
- `scripts/m6-bff-smoke.mjs`

**For the orchestrator:** nothing to add. Both projects are already in `Moav.slnx`, and `Microsoft.Data.Sqlite` and `Microsoft.AspNetCore.Mvc.Testing` are already declared centrally.
