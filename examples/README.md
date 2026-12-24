# Examples

Runnable consumers of the public SDKs. Both do the same walkthrough: discover the catalog, stream signals and reports,
read current state, query history and, when asked, run a discovered operation to its terminal outcome. They choose
streams from descriptors and contain no provider, entity or signal identifiers. Progress goes to stderr; stdout is one
JSON document in the gateway's wire format.

## Start a gateway

The examples need history enabled and, for operations, a provider catalog that declares some. This starts synthetic UAV A
with temporary storage on <http://127.0.0.1:5080>:

```sh
dotnet build src/Moav.Gateway/Moav.Gateway.csproj -c Release
node scripts/m6-example-host.mjs
```

## C#

```sh
dotnet run --project examples/dotnet/Moav.Examples.Console -c Release -- http://127.0.0.1:5080 \
  --operation-capability sampleGeneration --operation-input '{"count":3}'
```

## TypeScript (Node 20 or later)

From the repository root, after `npm ci` and `npm run build`:

```sh
npm run build --prefix examples/typescript
npm start --prefix examples/typescript -- http://127.0.0.1:5080 \
  --operation-capability sampleGeneration --operation-input '{"count":3}'
```

Omit the operation options to list operations without running one. `--timeout-seconds` bounds the whole run (default 60).
Operations are chosen by capability; the input must match the chosen operation's input schema.

## Package smoke test

```sh
node scripts/pack-m6.mjs --output artifacts/m6/packages
node scripts/m6-package-smoke.mjs --packages artifacts/m6/packages --suite all [--output <file>]
node scripts/m6-package-smoke.mjs --packages artifacts/m6/packages --suite isolation-negative [--output <file>]
node scripts/m6-browser-smoke.mjs --packages artifacts/m6/packages --browser chromium
```

The smoke runner takes Moav only from the given directory, which must hold all five artifacts of one version. It copies
them, these examples and a provider probe outside the repository, installs from the copy, compares both examples with
`contracts/fixtures/m6-examples/`, and runs the browser probe in Playwright Chromium. The `isolation-negative` suite
removes each artifact in turn and requires the restore, the install and the runner to fail. Set `MOAV_NODE20` to a Node
20 executable to also run the TypeScript example with it.

The scripts need Node 24, `npm ci`, `npx playwright install chromium` and access to nuget.org and the npm registry for
third-party packages. Summaries are written below `artifacts/m6/package-smoke/` unless `--output` says otherwise.
Nothing is published.

Helper tests run with `node --test "scripts/m6-package-probes/*.test.mjs"`.
