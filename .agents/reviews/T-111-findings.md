### M1. The load and endurance jobs pass when the supported workload fails
**Where:** `scripts/load/Program.cs:126` and `:194`, `scripts/load/Run.cs:309`, `.github/workflows/ci.yml:154`

```csharp
status = failures.Count > 0 ? "failed" : findings.Count > 0 ? "passed-with-findings" : "passed",
...
return failures.Count == 0 ? 0 : 1;
```
```csharp
findings.Add($"History loss under the supported workload (reports lost per phase: "
```

**Failure:** disclosed history loss and missed latency targets are only findings, so they never change the exit code. The 15-minute run lost 67% of its reports and exited 0. A regression to 95% loss would leave `load-smoke` and the scheduled endurance job green. The README documents this meaning, but a green job still can't serve as release evidence.

**Minimal fix:** add a `--release` mode, used by `endurance.yml`, in which any supported-workload loss or missed target is a failure. For `load-smoke`, gate on a recorded loss ceiling, as the coverage gates do.

### M2. No CI job runs the Playwright suite for the served demo
**Where:** `.github/workflows/ci.yml:126` and `:142-144`

```yaml
- run: npm run test:e2e --workspace @moav/demo
```
```yaml
- run: node scripts/compose-check.mjs --self-test
- run: node scripts/compose-check.mjs
- run: node scripts/compose-smoke.mjs
```

**Failure:** `deploy/README.md:29` names `deploy/e2e/playwright.config.ts` as the check for the served demo's states, recovery, accessibility and page width. No workflow calls it. An nginx or image change that breaks the served demo's recovery or accessibility would pass CI. This is separate from the accepted local Docker deferral, since the `compose` job already uses Docker.

**Minimal fix:** in the `compose` job, add `npm ci`, the browser install and `npx playwright test --config deploy/e2e/playwright.config.ts`.

### M3. An eight-hour run would report that it was not run
**Where:** `scripts/load/Program.cs:164`

```csharp
notRun = new[] { "8-hour release endurance" },
```

**Failure:** the value is hard-coded. The eight-hour job in `endurance.yml` would upload results saying the eight-hour run did not happen. The two-hour run is never listed as missing either, even in a smoke result.

**Minimal fix:** derive `notRun` from `mode` and the completed duration.

### L1. The Compose smoke never proves the BFF reaches the gateway
**Where:** `scripts/compose-smoke.mjs:137`, `deploy/compose.yaml:88`

```js
await step('start the bff and benchmark profiles', () => stack.up(['bff', 'benchmark']));
```
```yaml
test: ['CMD', 'bash', '/usr/local/bin/probe.sh', '/health/live']
```

**Failure:** `/health/live` returns 200 whenever the process runs. With a wrong `Bff__Gateways__0__BaseAddress`, the smoke still passes.

**Minimal fix:** after startup, poll the BFF's `/health/ready` and assert that the body reports `primary` as `connected`. Checking the status code isn't enough, because an unreachable gateway doesn't fail that endpoint.

### L2. Linux results omit the processor
**Where:** `scripts/load/Program.cs:141`

```csharp
processor = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
```

**Failure:** this is a Windows variable, so results from the Ubuntu runners record `null`. `verification.md:3` requires the machine to be recorded.

**Minimal fix:** on Linux, read `model name` from `/proc/cpuinfo`.

### L3. The tool manifest has a duplicate key
**Where:** `dotnet-tools.json:10` and `:15`

```json
"coverlet.console": {
```

**Failure:** the same key appears twice with identical content. If someone updates only the first entry, a last-key-wins parser keeps the old version. I didn't check how `dotnet tool restore` handles it. `dotnet-coverage` is also listed, but `coverage.mjs` doesn't use it.

**Minimal fix:** delete the duplicate, and remove `dotnet-coverage` if nothing else needs it.

