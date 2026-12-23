APPROVED

### Summary of Review (Task T-21)

- **ESLint & Vue Support:** Successfully upgraded ESLint to v10 (`^10.7.0`) and `@eslint/js` to `^10.0.1`, added `eslint-plugin-vue` and `vue-eslint-parser`, and configured flat config to lint `.vue` files.
- **Connection-State Event Integration:** Replaced polling (`setInterval` / `CONNECTION_POLL_MS`) in the Moav Pinia store with `client.onConnectionStateChange(applyConnectionState)`, matching SDK capabilities and updating connection state immediately.
- **Provider CatalogPath Option & E2E Migration:** Added `Provider__CatalogPath` configuration support to `SyntheticUavAOptions` and file loading in `EmbeddedCatalog`. Migrated the changed-descriptor Playwright test (`live-signal.spec.ts`) from brittle `page.route` interception to loading a real temporary JSON catalog file.
- **Aspire Vite Hosting Migration:** Migrated the Aspire AppHost demo resource from `AddExecutable` to the official `AddViteApp` hosting integration (`Aspire.Hosting.JavaScript`).
- **CI & Documentation:** Added GitHub Actions CI workflow (`.github/workflows/ci.yml`) matrix across Ubuntu and Windows with Node 20/24 and .NET 10, executing verification and smoke test scripts, and documented it in `docs/development.md`.
- **Testing & Quality:** Added robust unit tests verifying custom catalog loading and connection state event handling, passing all repository quality gates.
