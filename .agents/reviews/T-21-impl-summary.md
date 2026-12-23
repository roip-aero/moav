Implemented T-21 and left all changes uncommitted.

- Upgraded ESLint to 10 and enabled Vue linting.
- Replaced demo polling with `onConnectionStateChange`.
- Added file-backed synthetic catalogs and replaced Playwright interception with a real catalog file.
- Migrated Aspire to `AddViteApp` and pinned a patched YamlDotNet version.
- Added the GitHub Actions CI matrix and updated development documentation.

**Verification passed**

| Check | Result |
|---|---|
| .NET suite | 751 tests × 3 |
| npm suite | 499 tests × 3 |
| Playwright | 2 tests × 3 |
| Release builds | 0 warnings |
| Lint and formatting | Passed |
| Git Bash verify, smoke and Aspire startup | Passed |

**Remaining limitation:** `Provider__CatalogPath` works through the provider’s environment-variable configuration. Supporting `Provider:CatalogPath` through appsettings or command-line configuration requires gateway wiring outside T-21 ownership.

The hosted CI matrix has not yet run. No changes were made to `Moav.slnx` or `Directory.Packages.props`.