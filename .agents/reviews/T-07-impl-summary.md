Fixed all four T-07 blockers and added regression tests.

- Failed SignalR batch or gap sends disconnect the affected client and release registrations.
- Catalog ETags hash the serialized representation.
- Explicit JSON null options fail normal startup and `--validate-config` with the option path.
- HTTP 405 responses include complete ProblemDetails and a stable error code.

Changes are confined to `src/Moav.Gateway/` and `tests/Moav.Gateway.Tests/`.

**Verification:** Release solution and project builds passed with zero warnings or errors. All 114 gateway tests passed. Both project formatting checks passed.

Changes remain uncommitted.