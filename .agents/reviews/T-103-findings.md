APPROVED

All acceptance criteria for task T-103 have been fully and correctly satisfied:

- **Docker Compose Stack & Configuration**: `deploy/compose.yaml` starts `gateway` and `demo` by default, with `bff` and `benchmark` profiles and no empty profiles. History and requests databases reside in separate named volumes (`history-data`, `requests-data`) along with their WAL and SHM files. No external collector, broker, or database services are required.
- **Security & Network Constraints (ENV-01)**: All published ports bind exclusively to `127.0.0.1`. Inter-service communication occurs over an internal Docker network (`internal: true`). `AllowedHosts` and CORS origin allowlists (`Gateway__AllowedOrigins__*`) are explicitly configured. Containers run as non-root users (`$APP_UID` and `101`) and define robust health checks targeting `/health/live` and `/health/ready`.
- **Static Compose Check (`compose-check.mjs`)**: Validates Compose and Docker files statically without requiring a Docker engine. Includes a comprehensive `--self-test` mode with a violating fixture and YAML syntax guardrails.
- **Compose Smoke Test (`compose-smoke.mjs`)**: Exercises the full lifecycle (build, start, readiness wait, catalog query, live value read, gateway restart, state survival verification for history and requests, and cleanup). Exits gracefully with a clear message if Docker is unavailable.
- **Playwright E2E Tests (`deploy/e2e/demo.spec.ts`)**: Thoroughly tests layout, named landmarks (`banner`, `navigation`, `main`), loading/empty/error states with gateway interruption and recovery, accessibility (`@axe-core/playwright` with zero serious/critical violations including contrast), control naming (`expectNamedControls`), and viewport responsiveness (375x812 and 1440x900 with zero horizontal scroll). `apps/demo/src/App.vue` changes are strictly limited to accessibility attributes (`aria-label`).
- **Build Context Hygiene**: `.dockerignore` correctly excludes `.git`, `.agents`, host `node_modules`, and local databases (`*.db`, `*.sqlite*`).
- **Project Structure Integrity**: `Moav.slnx` and `Directory.Packages.props` remain unmodified.
