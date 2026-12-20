# Development guide

How to build and verify Moav locally. Commands are independent of any CI provider.

## Tested prerequisites

| Tool | Tested version | Notes |
| --- | --- | --- |
| .NET SDK | 10.0.405 | Pinned in `global.json` with `rollForward: latestFeature` (10.0.405 or any later 10.0 patch or feature band) |
| Node.js | 24.21.0 (LTS) | Development uses a supported Node LTS. The private root workspace declares `engines.node >= 20.19` because its ESLint 9 tooling needs it. Published packages such as `@moav/client` declare the Node 20 compatibility floor separately; that floor is tested in a separate job (roadmap M9) and is not yet exercised |
| npm | 11.19.0 | One `package-lock.json` for all workspaces |
| OS | Windows 11 (Git Bash and PowerShell 5.1) | The scripts are also POSIX `bash` compatible |

No database server, message broker, container runtime or telemetry collector is required for the fast checks.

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

## Conventions

- Add a .NET project under `src/`, `providers/` or `tests/` only when it contains working code, then add it to `Moav.slnx`.
- Add a NuGet dependency by adding a `PackageVersion` to `Directory.Packages.props` and a version-less `PackageReference` to the project.
- Add an npm workspace under `packages/` or `apps/`. Give it `build` and `test` scripts, which the root scripts pick up automatically. The root `lint` and `format:check` scripts already cover every workspace through the shared ESLint and Prettier configuration.
- Use only invented synthetic data. See the [specification scope](specification/README.md#scope-and-trust).
