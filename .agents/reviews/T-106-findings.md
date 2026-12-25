APPROVED

T-106 implementation successfully meets all acceptance criteria:

1. **Coverage Gates (`scripts/coverage.mjs` & `scripts/coverage-gates.json`)**:
   - Correctly defines the four required coverage groups (Core domain/ordering/lifecycle at 90%, C# SDK at 85%, TypeScript SDK at 85%, Application services at 80%) with generated code excluded.
   - Handles shortfalls appropriately by gating at measured values rounded down, listing open shortfalls, and exiting non-zero when thresholds fail.
   - Robust `--self-test` suite covering pass/fail scenarios.

2. **Clean-Installation Check (`scripts/verify-clean.mjs`)**:
   - Isolates HOME, NuGet caches, and npm config against local machine feeds/caches, relying strictly on `nuget.org` and public npm registry.
   - Clones HEAD into a temporary workspace, runs restore, build, test, package packing, SDK consumption smoke tests, and ensures cleanup on both success and failure.

3. **CI Workflow Integration (`.github/workflows/ci.yml` & `.github/workflows/endurance.yml`)**:
   - Preserves existing Ubuntu/Windows matrix and Node 20/24 configurations alongside smoke and M6 jobs.
   - Adds coverage, distributed tests, Playwright, compose-check/smoke, load smoke, and clean installation jobs while keeping `contents: read` permissions and publishing nothing.
   - Segregates two-hour and eight-hour endurance runs into `endurance.yml` (scheduled / workflow dispatch).

4. **Project Files**:
   - `Moav.slnx` and `Directory.Packages.props` were left untouched.
