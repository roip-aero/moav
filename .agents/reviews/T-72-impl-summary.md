**T-72 is not ready to accept: verify commands 4–7 have not been run, so the new script code is untested.** Running `node scripts/…` and `npx` needs an approval this session can't give, and I did not try to get around it. `npm start` with arguments was refused too.

**Verify commands**

| # | Command | Result |
|---|---|---|
| 1 | Build gateway | Passed, 0 warnings |
| 2 | Build console example | Passed, 0 warnings |
| 3 | `npm run build --workspace @moav/client` | Passed |
| 4 | `pack-m6.mjs` | **Not run** |
| 5 | Package smoke, `--suite all` | **Not run** |
| 6 | Package smoke, `--suite isolation-negative` | **Not run** |
| 7 | Browser smoke | **Not run** |
| 8 | Architecture tests | 104 passed |

Please run 4–7 in order. There is an `artifacts/m6/packages` folder from before, but run step 4 again so the packages are fresh.

**Other checks that passed**
- `npm run lint`, `npm run format:check` and `npm test` (669 client tests passed with 1 skipped, 59 demo tests).
- The C# selection tests (7) and TypeScript selection tests (6).
- `dotnet format` for the console, test and provider probe projects, and a build of the provider probe.
- The C# example against a real gateway: its operation succeeded with samples `[72, 45, 59]`, and the report values I checked match the fixtures. I did not run the full automated comparison.

**What changed this round**
- Both smoke scripts now accept exactly the arguments in the verify list.
- The browser smoke now works on its own: it installs the tarball and starts its own gateway.
- `--node20` is replaced by the `MOAV_NODE20` environment variable, and `--summary` by `--output`. The `MOAV_BROWSER_CHANNEL` override is gone.
- Four new files in `scripts/m6-package-probes/` are **untracked**, so include them when committing: `consumers.mjs`, `feed.mjs`, `feed.test.mjs` and `harness.mjs`.

**Acceptance criteria**

| Criterion | State |
|---|---|
| C# and TypeScript examples | C# ran end to end. TypeScript compiles and its selection tests pass, but it was not run against a gateway. |
| Isolated installation from packed artifacts | Written, not run. The runner takes Moav only from `--packages` and fails on a missing artifact. |
| Provider probe | Builds against the source projects. The packed-package build and conformance run were not run. |
| Both examples compared with shared fixtures | Written, not run by the script. |
| Browser probe and Node 20 | Written, not run. The installed Chromium headless shell matches the repository's Playwright. Node 20 runs only if `MOAV_NODE20` is set. |
| Nonzero exit, cleanup and summary | Written, not run. This includes the probe helper tests (`feed.test.mjs` among them). |
| `Moav.slnx` and `Directory.Packages.props` | Not edited. No projects or packages need adding; the examples and probes stay out of the solution on purpose. |
