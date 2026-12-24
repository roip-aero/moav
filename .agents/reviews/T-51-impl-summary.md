Implemented T-51. The delay came from synchronous catalog compilation, which consumed 2.59 seconds during cold shutdown.

- `ProviderHostedService.cs` now stops waiting for compilation when shutdown begins.
- `ScriptedProviderTests.cs` adds a deterministic regression test for shutdown during blocked compilation.

The original three-second bounds remain unchanged. The immediate-stop test completed in **0.71 seconds**.

Verification passed:
- Release builds with zero warnings.
- All 149 Gateway tests passed three consecutive times.
- Formatting checks passed for both projects.

Only the two listed files changed. Changes remain uncommitted.