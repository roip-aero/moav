APPROVED

### Review Summary

The implementation for task **T-51** ("Fix slow immediate gateway shutdown (history hosting)") successfully addresses the root cause of intermittent slow shutdowns during immediate start-then-stop cycles.

#### Key Findings & Verification:
1. **Root Cause Resolved:** Previously, `CatalogCompiler.Compile` ran synchronously inside `StartCoreAsync`, blocking the startup task. During an immediate shutdown, `StopCoreAsync` awaited `startup`, forcing shutdown to wait for catalog compilation to finish.
2. **Elegant Asynchronous Unblocking:** 
   - `ProviderHostedService` now wraps catalog compilation in `Task.Run` and awaits it via `.WaitAsync(cancellationToken)` using the startup cancellation token.
   - When shutdown triggers `startupCts.Cancel()`, `WaitAsync` throws `OperationCanceledException`, allowing `StopCoreAsync` to bypass waiting for compilation to finish.
   - A safe background continuation (`ContinueWith(...)` on faulted) prevents unobserved task exceptions from the detached compilation thread.
3. **Test Coverage:** 
   - Added `Shutdown_releases_provider_while_catalog_compilation_is_still_running` in `ScriptedProviderTests.cs` using an injected delayed compiler to deterministically verify that gateway shutdown releases the provider even while compilation is still in flight.
   - Existing 3-second shutdown bounds and test assertions are preserved without weakening.
4. **Constraints Respected:** 
   - `Moav.slnx` and `Directory.Packages.props` were not modified.
   - Clean, idiomatic C# code following Moav architecture and coding standards.
