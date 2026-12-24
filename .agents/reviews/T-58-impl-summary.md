Implemented **T-58** in the TypeScript SDK, including operation discovery, submission, execution, request queries, cancellation and recoverable SignalR watches.

Added runtime validation, lossless numeric submission, same-key retries, discriminated terminal outcomes, shared-fixture tests, real gateway integration tests and README documentation. Local waits use REST polling and can be aborted without cancelling server work.

**Verification passed**
- npm lint, formatting and build
- npm tests — 629 passed, 1 skipped
- Gateway Release build — zero warnings or errors
- Gateway tests — 270 passed, 1 skipped
- .NET formatting checks

Changes are confined to the owned SDK files and remain uncommitted. No new projects or packages are required. Browser and Node 20 execution were not independently tested.