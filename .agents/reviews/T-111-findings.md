APPROVED

### Summary of Changes Reviewed (Task T-111)
- **M1 (Load & Endurance Job Verdicts):** Added `--release` flag to `Moav.Load`, implementing strict failure gating (`Gates.Release` and `Gates.Ceilings`) for history loss, delivery loss, and missed latency targets under supported workloads. Added comprehensive self-checks in `SelfCheck.cs`.
- **M2 (Playwright in CI):** Added `npm ci`, Playwright browser installation, and test execution (`npx playwright test --config deploy/e2e/playwright.config.ts`) to the `compose` job in `.github/workflows/ci.yml`.
- **M3 (Dynamic `notRun` Reporting):** Replaced hardcoded "8-hour release endurance" string in results reporting with dynamic calculation based on run mode and duration (`Gates.NotRun`).
- **L1 (Compose BFF Connectivity Proof):** Updated `scripts/compose-smoke.mjs` to poll BFF `/health/ready` and verify that the gateway connection state is `connected`, plus added a self-test for the check.
- **L2 (Cross-Platform Processor Recording):** Implemented `Machine.Processor()` to correctly read model name from `/proc/cpuinfo` on Linux alongside Windows environment variables.
- **L3 (Tool Manifest Cleanup):** Cleaned up `dotnet-tools.json` by removing duplicate entries and unused tools (`dotnet-coverage`), verified via `coverage.mjs` self-test.
- **Guardrails Respected:** `Moav.slnx` and `Directory.Packages.props` remain unmodified.
