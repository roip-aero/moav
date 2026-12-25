APPROVED

All acceptance criteria for Task T-94 are fully met:
- **APP-02**: Operations are correctly discovered and listed by source from `getOperations` with version, capabilities, target policy, timeout bounds, cancellable and progress support. No hardcoded operation IDs or JSONForms are used.
- **APP-02, ADR-015**: The JSON editor is seeded from the input schema and validated client-side using `compileSchema` (`inputValidator`), with every schema violation listed by path. Target entity selection and timeout bounds (`timeoutMs`) are properly enforced according to operation descriptors.
- **OPS-01**: Submissions show the durable 202 request ID immediately. Ambiguous network failures correctly retry with the same idempotency key, while edited inputs generate a new idempotency key, fully verified via Vitest unit tests.
- **OPS-02, OPS-03**: Request list and detail views successfully track lifecycle status, progress, event logs, results, and errors through `watchRequests`, with fallback reconciliation via `getRequest` upon reconnection. Rejected, succeeded, failed, cancelled, timed out, and invalid output states are visually and textually distinct. Cancellation is restricted to cancellable, non-terminal requests.
- **Request Tracking & Lifecycle**: Tracking persists across workspace navigation and properly disposes of its watch upon session stop. The request list is bounded to 100 items with a truncation notice.
- **E2E & Unit Testing**: Playwright tests against Provider=Demo thoroughly cover workflow 4 (success with progress, schema rejection, cancellation, timeout, and invalid output), complemented by robust Vitest unit tests for the store and schema validation logic.
- **Configuration Integrity**: `Moav.slnx` and `Directory.Packages.props` remain unmodified.
