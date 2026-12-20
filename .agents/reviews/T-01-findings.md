- **`Directory.Packages.props:9`** — `ExtensionsPlatformVersion` pins four `Microsoft.Extensions.*` packages to `10.11.1`, violating the binding `10.0.x` requirement in `.agents/context/architecture.md:79`. Pin compatible `10.0.x` versions or obtain an explicit orchestrator exception.
- **`scripts/workspaces.mjs:11`, `package-lock.json:543`, `docs/development.md:10`** — The declared Node `>=20` compatibility floor is unsupported. [`import.meta.dirname` requires Node 20.11+](https://nodejs.org/download/release/v20.11.0/docs/api/esm.html), and the locked `eslint-visitor-keys` requires Node 20.19+ on Node 20. Use `fileURLToPath(import.meta.url)` for path resolution, select compatible tooling dependencies, and separately test and document the exact Node 20 version.
- **`scripts/verify.sh`** — Git records mode `100644`, so the documented direct invocation fails with permission denied on POSIX checkouts. Commit the executable bit using `git update-index --chmod=+x scripts/verify.sh`.

## Notes (non-blocking)

- The worktree contains exactly one tracked `package-lock.json`, despite its omission from the supplied diff.
- Confirmed .NET SDK `10.0.405`. ESLint, Prettier and empty-workspace build/test commands passed on Node `24.21.0`.
- Full verification scripts were not executed because they modify dependencies and build outputs. No files were edited.