# Development guide

How to build and verify Moav locally. Commands are independent of any CI provider.

## Tested prerequisites

| Tool | Tested version | Notes |
| --- | --- | --- |
| .NET SDK | 10.0.405 | Pinned in `global.json` with `rollForward: latestFeature` (10.0.405 or any later 10.0 patch or feature band) |
| Node.js | 24.21.0 (LTS) | Development uses a supported Node LTS. The private root workspace declares `engines.node >= 20.19` for ESLint 10 and Vite. CI tests the latest Node 20 and 24 releases |
| npm | 11.19.0 | One `package-lock.json` for all workspaces |
| OS | Windows 11 (Git Bash and PowerShell 5.1) | The scripts are also POSIX `bash` compatible |

No database server, message broker, container runtime or telemetry collector is required for the fast checks. Compose needs Docker, and the browser tests need Microsoft Edge.

## Startup modes

| Mode | Command, from the repository root | Gateway | Demo |
| --- | --- | --- | --- |
| Native | `dotnet run --project src/Moav.Gateway -- --Provider:Type=Demo`, then `npm run dev --workspace @moav/demo` | <http://127.0.0.1:5080> | <http://127.0.0.1:5173> |
| Hybrid | `docker compose -f deploy/compose.yaml up --build gateway`, then `npm run dev --workspace @moav/demo` | Container, <http://127.0.0.1:5080> | Local, <http://127.0.0.1:5173> |
| Aspire | `dotnet run --project src/Moav.AppHost` | Assigned by Aspire | Port 5173 |
| Compose | `docker compose -f deploy/compose.yaml up --build` | <http://127.0.0.1:5080> | <http://127.0.0.1:8080> |

The demo needs `npm ci` and `npm run build --workspace @moav/client` first, except under Compose. Details are under
[Run the demo](#run-the-demo). For the hybrid mode, Vite proxies `/api` and `/hubs` to `MOAV_GATEWAY_URL`, which
defaults to the address above.

Under Aspire, `Bff:Enabled=true` adds the reference BFF and `Demo:Enabled=false` leaves out the Vue app.

Compose profiles `bff` and `benchmark` add the reference BFF on port 5090 and a benchmark gateway on port 5081, for
example `docker compose -f deploy/compose.yaml --profile bff up --build`. The [Compose guide](../deploy/README.md)
lists port variables and checks. Stop with `docker compose -f deploy/compose.yaml down`.

### Volumes and data

| Compose volume | Holds |
| --- | --- |
| `history-data` | History database with its `-wal` and `-shm` files |
| `requests-data` | Request ledger with its `-wal` and `-shm` files |
| `bff-data` | BFF records |
| `benchmark-history-data`, `benchmark-requests-data` | Benchmark gateway databases |

`down` keeps the volumes. `docker compose -f deploy/compose.yaml down --volumes` **deletes the data**. Natively, set
`History:Path` and `Requests:Path` to keep databases at a chosen location. A gateway with a full one-hour history (about
5 GiB at the supported load) takes about 3 minutes to start.

### Browser origin allowlist

Requests without an `Origin` header, and loopback origins on any port, are accepted. Any other origin gets 403 on
`/api/v1` and on the hub. To accept more, list them as `scheme://host[:port]` without a path or wildcard:

```sh
dotnet run --project src/Moav.Gateway -- --Provider:Type=Demo --Gateway:AllowedOrigins:0=https://dashboard.example.test:8443
```

In environment variables write `Gateway__AllowedOrigins__0`. `AllowedHosts` separately limits the host names the
gateway answers to. Origin filtering does not authenticate users.

### Validate configuration

```sh
dotnet run --project src/Moav.Gateway -- --Provider:Type=Demo --validate-config
```

It exits 0 when the settings and catalog are valid, and 1 with the option path otherwise. It creates no database and
starts no ingestion.

### Telemetry export

Traces, metrics and structured logs are exported over OTLP only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. In
PowerShell, with your own collector listening on the address:

```powershell
$env:OTEL_EXPORTER_OTLP_ENDPOINT = 'http://127.0.0.1:4317'
dotnet run --project src/Moav.Gateway -- --Provider:Type=Demo
```

Aspire sets this for its dashboard. Under Compose, add the variable to a service; the stack has no collector. An
unreachable collector does not stop ingestion.

### Coverage

```sh
node scripts/coverage.mjs --self-test
node scripts/coverage.mjs
```

The second command measures branch coverage for four groups and fails below each group's target in
`scripts/coverage.mjs`. [`coverage-gates.json`](../scripts/coverage-gates.json) can record a lower floor for a group that
has an open shortfall; it currently records none. Reports go to `artifacts/coverage/`.

### Load and endurance

```sh
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --smoke
dotnet run --project scripts/load/Moav.Load.csproj -c Release
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 00:15:00
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 02:00:00 --retention-minutes 60
dotnet run --project scripts/load/Moav.Load.csproj -c Release -- --duration 08:00:00 --release
```

In order: a correctness check of under 3 minutes, the benchmark matrix, and the 15 minute, two-hour and eight-hour
runs. Use a quiet machine with several GB free for anything but `--smoke`. Only `--release` fails on a missed target.
See [results and exit codes](implementation/evidence/m9/performance/README.md). CI runs the long jobs only from
[`endurance.yml`](../.github/workflows/endurance.yml).

### Which commands were run for M9

Status on 2026-12-26 on Windows. "Not run" means not run as written for the M9 record.

| Command | Status |
| --- | --- |
| `dotnet build`, `dotnet test`, `dotnet format --verify-no-changes`, `npm run build`, `npm run lint`, `npm run format:check`, `npm test` | Run |
| `npm run test:e2e --workspace @moav/demo` | Run |
| `node scripts/coverage.mjs` and its `--self-test` | Run |
| `node scripts/compose-check.mjs` and its `--self-test` | Run |
| Load `--smoke` | Run |
| Load benchmark, 15 minute, two-hour and eight-hour | Run at earlier commits, see [evidence](implementation/evidence/m9/performance/README.md) |
| `--validate-config` with the `Demo` provider | Run |
| Native gateway with the `Demo` provider | Run, with `-c Release`, a seed and another port |
| Vite dev server, hybrid mode, Aspire `dotnet run` | **Not run**. The AppHost distributed tests ran |
| Extra origin, telemetry export variable | **Not run** as written. Covered by gateway tests and the load OTLP phase |
| All `docker compose` commands | **Not run**. An earlier Compose smoke run passed |
| `verify.sh`, `verify.ps1`, `dotnet restore`, `npm ci`, `dotnet format` and `npm run format` without verification, OpenAPI generation | **Not run** |
| `verify-clean.mjs`, `verify-m6.mjs` and package probes, smoke scripts, `history-load`, BFF scripts, `m8-walkthrough.mjs`, manual demo and runbook commands | **Not run** |

## Repository layout

| Path | Purpose |
| --- | --- |
| `Moav.slnx` | Solution for every .NET project |
| `Directory.Build.props` | Shared build settings: `net10.0`, nullable, deterministic, analyzers (`latest-recommended`), warnings as errors, code style enforced in build. Projects ending in `.Tests` become xUnit v3 test projects automatically |
| `Directory.Packages.props` | Central NuGet versions. Projects declare `PackageReference` without versions |
| `.editorconfig` | Formatting and analyzer severities for C#, TypeScript and config files |
| `package.json` | npm workspaces `packages/*` and `apps/*`. Root scripts fan out to workspaces |
| `tsconfig.base.json`, `eslint.config.js`, `.prettierrc.json` | Strict TypeScript, ESLint (flat config, typescript-eslint strict) and Prettier |
| `scripts/verify.sh`, `scripts/verify.ps1` | Fast repository verification |

## Commands

| Task | Command |
| --- | --- |
| Fast verification (everything below) | `scripts/verify.sh` or `./scripts/verify.ps1` |
| Restore | `dotnet restore Moav.slnx` and `npm ci` |
| Build | `dotnet build Moav.slnx -c Release` and `npm run build` |
| Format check | `dotnet format Moav.slnx --verify-no-changes` and `npm run format:check` |
| Apply formatting | `dotnet format Moav.slnx` and `npm run format` |
| Lint | Analyzers run during `dotnet build`; `npm run lint` |
| Tests | `dotnet test --solution Moav.slnx -c Release` (Microsoft.Testing.Platform mode, set in `global.json`; use `--project <csproj>` for one project) and `npm test` |

Pass `--skip-npm` / `--skip-dotnet` (bash) or `-SkipNpm` / `-SkipDotnet` (PowerShell) to run one half. Running the PowerShell script may need `powershell -ExecutionPolicy Bypass -File scripts/verify.ps1` where script execution is restricted.

## REST contract

With a provider configured, the gateway publishes the REST contract at `/openapi/v1.json`. After changing routes or wire models, run `npm run generate:openapi -w @moav/client` from the repository root and include the updated `packages/client/src/generated/rest.ts` in the change. The script builds the gateway with synthetic configuration and generates the document under `src/Moav.Gateway/obj` without a listening server. Root `npm test` repeats generation in memory and fails on stale types. The SDK still validates incoming JSON at runtime.

## Continuous integration

[CI](../.github/workflows/ci.yml) runs on pull requests and pushes to `main`. Each combination of Ubuntu and Windows with Node 20 and 24 uses the .NET 10 SDK from `global.json`. The jobs run `bash scripts/verify.sh` or `./scripts/verify.ps1`, including `npm ci`, Vue and TypeScript linting, formatting, builds and tests. A separate Ubuntu job runs `npm ci` and `bash scripts/smoke.sh` with Node 24. That job skips browser installation.

The separate [M6 job](../.github/workflows/ci.yml) installs Chromium and exercises the packages on Node 24 and a separate Node 20 executable.

## Verify M6 and consume local packages

From a clean checkout use the pinned .NET SDK and Node 24. Run these commands at the repository root. To include the Node 20 consumer, set `MOAV_NODE20` to its absolute executable path before verification. Leave Node 24 on PATH for tooling. An unset variable records a skipped consumer. Run the gate on its own, because the tests rebuild .NET projects and other processes can hold those files on Windows.

```sh
npm ci
npx playwright install chromium
node scripts/verify-m6.mjs
```

Equivalent entry points are `./scripts/verify-m6.ps1` in PowerShell and `sh scripts/verify-m6.sh` in a POSIX shell. On Linux use `npx playwright install --with-deps chromium` if browser libraries are missing. The command builds and tests every .NET test project and npm workspace, checks OpenAPI drift and runs the package probes. It stops with a nonzero exit code at the first failed stage. It prints its fresh directory under `artifacts/m6/`. Keep the five files in its `packages` directory together. The [exit record](implementation/m6-evidence.md) explains the checks.

Pass `--output <file>` to choose where the summary of versions, counts and outcomes goes. To compare the recorded evidence with a summary and to check its relative links, run

```sh
node scripts/verify-m6.mjs --check-evidence docs/implementation/m6-evidence.md --results artifacts/m6/verification.json
```

The wrappers accept the same arguments.

To repeat just the clean installation checks, choose a new empty output path and run

```sh
node scripts/pack-m6.mjs --output artifacts/m6/local
node scripts/check-package-metadata.mjs --input artifacts/m6/local --self-test
node scripts/m6-package-smoke.mjs --packages artifacts/m6/local --suite isolation-negative
node scripts/m6-package-smoke.mjs --packages artifacts/m6/local --suite all
```

The probes create temporary consumers outside the checkout, restore Moav packages from the local feed with a separate NuGet cache, install the npm tarball, and run the examples against temporary synthetic gateways. Allow registry access for third-party dependencies. Removing each artifact in turn must break the corresponding installation. Nothing is published.

## Start the reference BFF

In one terminal run

```sh
dotnet build src/Moav.Gateway/Moav.Gateway.csproj -c Release
node scripts/m6-example-host.mjs --port 5080
```

In another run `dotnet run --project examples/Moav.Examples.Bff/Moav.Examples.Bff.csproj -c Release`. Open [status](http://127.0.0.1:5090/api/status) and [collection](http://127.0.0.1:5090/api/collection). The [BFF](../examples/Moav.Examples.Bff/README.md) keeps its own SQLite records while the gateway uses temporary history. Stop each with Ctrl+C. For a disposable two-consumer run use `node scripts/m6-bff-smoke.mjs --output artifacts/m6/bff.json`.

## Live demo

The full script, with clicks, expected results, screenshots and troubleshooting, is the
[live demo runbook](../apps/demo/README.md#live-demo-runbook). From the repository root, set up once:

```sh
npm ci
npm run build --workspace @moav/client
npm run build --workspace @moav/demo
```

Start the gateway with all three sources and history, then, in a second terminal, the application on
<http://127.0.0.1:4173>:

```sh
dotnet run --project src/Moav.Gateway -c Release -- --Provider:Type=Demo --Provider:Seed=17 --Provider:IntervalMs=200 --History:Enabled=true
```

```sh
npm run preview --workspace @moav/demo
```

Then:

1. [Discover, subscribe and release](../apps/demo/README.md#1-discover-subscribe-release) on **Live**.
2. [Compare history, zoom, open a report and export](../apps/demo/README.md#2-compare-history-zoom-open-the-report-export).
3. [Inject repeated, late and invalid observations](../apps/demo/README.md#3-repeated-late-and-invalid-observations).
4. [Follow requests to each ending](../apps/demo/README.md#4-requests-and-each-way-they-end) on **Operations**.
5. [Lose a source, then the connection](../apps/demo/README.md#5-lose-a-source-then-the-connection).
6. [Restart with each standalone source](#standalone-restarts), keeping the page open.
7. [Burst with a slow consumer](../apps/demo/README.md#7-a-burst-and-a-slow-consumer):
   `npm run test:e2e --workspace @moav/demo -- w7.spec.ts --headed`.

### Standalone restarts

Stop the gateway with Ctrl+C, then start one of these. Stop it before the next one.

```sh
dotnet run --project src/Moav.Gateway -c Release -- --Provider:Type=SyntheticUavA --Provider:Dataset=Simulation --Provider:Seed=17 --Provider:IntervalMs=200 --History:Enabled=true
```

```sh
dotnet run --project src/Moav.Gateway -c Release -- --Provider:Type=SyntheticUavB --Provider:Seed=17 --Provider:IntervalMs=200 --History:Enabled=true
```

```sh
dotnet run --project src/Moav.Gateway -c Release -- --Provider:Type=GroundStation --Provider:Seed=17 --Provider:IntervalMs=200 --History:Enabled=true
```

### BFF run

With the `Demo` gateway running, start the [reference BFF](../examples/Moav.Examples.Bff/README.md) in another terminal
and open its [status](http://127.0.0.1:5090/api/status). The
[runbook](../apps/demo/README.md#optional-the-reference-bff) shows two downstream consumers.

```sh
dotnet run --project examples/Moav.Examples.Bff -c Release
```

The headless form of the three-source walkthrough, two BFF consumers and the restarts is
`node scripts/m8-walkthrough.mjs --output artifacts/m8/walkthrough.json`. The M8 record did not run it.

## Run the demo

Run commands from the repository root. For either UI path, install the locked dependencies with `npm ci` and run `npm run build --workspace @moav/client` to populate the SDK's `dist` exports. Repeat the build after SDK changes. Choose one path at a time because both use the same ports.

### Native gateway and Vite

1. Run `dotnet run --project src/Moav.Gateway -- --Provider:Type=SyntheticUavA`. The HTTP launch profile listens on `http://127.0.0.1:5080`. The gateway alone needs no npm setup.
2. Open [/health/live](http://127.0.0.1:5080/health/live) for process health. Wait for [/health/ready](http://127.0.0.1:5080/health/ready) to change from 503 to 200 as the catalog validates and ingestion starts. Inspect [/api/v1/system/info](http://127.0.0.1:5080/api/v1/system/info) and [/api/v1/catalog](http://127.0.0.1:5080/api/v1/catalog).
3. In another terminal run `npm run dev --workspace @moav/demo`. Open [Vite](http://127.0.0.1:5173). For a different gateway, set `MOAV_GATEWAY_URL` in that terminal before starting Vite. It proxies both `/api` and `/hubs`.
4. Choose the source if needed, an entity and a numeric signal. Check the live value, source timestamp and increasing ingestion sequence. Stop the gateway with Ctrl+C to see the disconnect, then stop Vite with Ctrl+C.

To check host-only behavior, run the gateway command with `--Provider:Type=None`. Liveness stays healthy, readiness stays at 503 and the API and hub are unmapped.

To try a different synthetic descriptor, copy `contracts/fixtures/a-overview/catalog.json`, change a signal display name or unit and bump the revision. Set `Provider:CatalogPath` in appsettings.json, set `Provider__CatalogPath` in the environment, or pass `--Provider:CatalogPath <absolute-path>` to the gateway. The command line takes precedence. Leave it unset for the embedded catalog.

### Provider types

A gateway process runs one provider type, chosen at startup. From the repository root run `dotnet run --project src/Moav.Gateway -- --Provider:Type=<type>`. It listens on `http://127.0.0.1:5080`. To switch, stop it with Ctrl+C and start it again.

| `Provider:Type` | Sources | Default instance ID |
| --- | --- | --- |
| `SyntheticUavA` | UAV A, fixture dataset. Add `--Provider:Dataset=Simulation` for the simulation dataset and its controls | `synthetic-uav-a` |
| `SyntheticUavB` | UAV B | `synthetic-uav-b` |
| `GroundStation` | Ground station | `ground-station` |
| `Demo` | A (simulation dataset), B and the station together | `demo.combined` |
| `Benchmark` | Load generator with no operations | `benchmark` |
| `None` | Host probes only | |

For example

```sh
dotnet run --project src/Moav.Gateway -- --Provider:Type=Demo --Provider:Seed=17
```

`Provider:Seed`, `Provider:IntervalMs`, `Provider:BufferCapacity` and `Provider:InstanceId` are optional. `Provider:CatalogPath` replaces the catalog of A or B only. In environment variables write `Provider__Type` and so on. Inspect [/api/v1/system/provider](http://127.0.0.1:5080/api/v1/system/provider) for the running sources and [/api/v1/operations](http://127.0.0.1:5080/api/v1/operations) for their controls. History keeps each occurrence's origin and catalog revision, so the same database can be used across provider types.

### Native history

History defaults to disabled. To record synthetic data, use a writable local directory and keep the path stable across restarts. From the repository root in PowerShell, run

```powershell
$database = Join-Path $env:TEMP 'moav-history.sqlite'
dotnet run --project src/Moav.Gateway -- --Provider:Type=SyntheticUavA --History:Enabled=true --History:Path="$database"
```

The example uses temporary storage. For persistent use, choose an absolute path outside the checkout. The default `moav-history.sqlite` resolves against the gateway process working directory. SQLite creates the file and manages its adjacent `-wal` and `-shm` files. Leave them together. To disable recording and restoration, restart with `--History:Enabled=false`. This leaves existing history on disk. The equivalent environment variables are `History__Enabled` and `History__Path`.

The [settings](../src/Moav.Gateway/Composition/HistoryOptions.cs) default to a queue of 2,048 reports, batches of 100 or a 100 ms flush interval, three write attempts and a five-second shutdown deadline. The gateway checks retention every minute. It keeps 60 minutes by receipt time by default, trimming earlier under the provisional 10 GiB budget. Configure `History:RetentionMinutes`, `History:MaintenanceBatchSize` (at most 10,000 reports) and `History:BudgetBytes` (minimum 256 MiB to allow for the WAL) as needed.

The [M3 sustained fixture](implementation/evidence/m3/README.md#sustained-measurements) uses `--History:Capacity=2048`. This is the current recorder default. The former 1,024-slot queue lost reports during a stall on the test machine.

Use Ctrl+C to drain the recorder. On restart the gateway opens and migrates the database, then replays compatible retained observations through a fixed committed position before starting live ingestion. Restored values carry the previous session and sequence in `restoredFrom`. The new session starts its own sequence. Check `GET /api/v1/history/availability` for coverage and gaps. A crash can lose queued work. An expired or foreign recovery position requires a fresh snapshot and reconciliation with available history. If storage startup fails, live processing can continue with degraded history. Check the logs, path, write permissions and free space before restarting. Preserve the original files when investigating unsupported schemas or corruption.

Run `powershell -ExecutionPolicy Bypass -File scripts/history-load.ps1 --mode correctness --seed 53` or `bash scripts/history-load.sh --mode correctness --seed 53` for the isolated SQLite correctness fixture. See [M3 measurements](implementation/evidence/m3/README.md) for the separate sustained command and limits.

### Aspire

After the npm setup above, run `dotnet run --project src/Moav.AppHost`. Open the dashboard link printed by Aspire. AppHost sets `Provider__Type=SyntheticUavA`, waits for gateway readiness and passes the HTTP endpoint to the Aspire `AddViteApp` resource as `MOAV_GATEWAY_URL`. Follow the demo link (port 5173) and select a stream as above. Use the dashboard's Traces view to inspect a catalog or system info request. Health probes are excluded from tracing. Ctrl+C in the AppHost terminal stops both resources.

## Smoke test and trace evidence

After `npm ci`, run `bash scripts/smoke.sh` or `powershell -ExecutionPolicy Bypass -File scripts/smoke.ps1`. The scripts build the workspace SDK. A .NET 10 file app starts the gateway entry point in process on a temporary loopback Kestrel port. It waits for readiness, requests system info and subscribes before starting the Node client. Both SDKs receive live batches over SignalR. The test joins by observation reference and compares provider, entity, signal, source timestamp and integer value. It has a 60-second runtime deadline, returns nonzero on failure and disposes the clients and gateway. No running Aspire instance or OTLP collector is needed.

For the three-way check, use `MOAV_SMOKE_BROWSER=1 bash scripts/smoke.sh` or set `$env:MOAV_SMOKE_BROWSER='1'` before running the PowerShell script. This also starts Vite and checks a single rendered Vue row against the Node observation with that ingestion sequence. It uses installed Edge on Windows or Playwright Chromium elsewhere (`npx playwright install chromium`). Run `npm run test:e2e --workspace @moav/demo` separately with Edge for descriptor and disconnect checks.

The smoke listener prints the server Activity trace ID. A local run printed `GET /api/v1/system/info 200 trace cd888cb50e29f70ab7b2c6f36219f9c3`. That run matched `demo.uav-a / unit-a / a.level`, sequence `23`, source time `2026-12-22T01:53:07.9598402Z` and `38 count` in Vue and both SDKs. IDs and times vary per run. The browser and smoke checks run separately from fast verification.

## Conventions

- Add a .NET project under `src/`, `providers/` or `tests/` only when it contains working code, then add it to `Moav.slnx`.
- Add a NuGet dependency by adding a `PackageVersion` to `Directory.Packages.props` and a version-less `PackageReference` to the project.
- Add an npm workspace under `packages/` or `apps/`. Give it `build` and `test` scripts, which the root scripts pick up automatically. The root `lint` and `format:check` scripts already cover every workspace through the shared ESLint and Prettier configuration.
- Use only invented synthetic data. See the [specification scope](specification/README.md#scope-and-trust).
