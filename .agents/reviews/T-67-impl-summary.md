Both items are done: the 31st connection now gets a `CONNECTION_LIMIT_EXCEEDED` error, and the TypeScript client has tests reading the shared fixtures. No review findings file existed for this task. Nothing is committed, and no new packages or projects are needed.

**By acceptance criterion**

- **Current report and schema reads (SDK-01, API-01):** the two gateway endpoints and their tests are unchanged from round 1. Neither SDK has client methods for them yet; `TASKS.json` gives those to T-69 (.NET) and T-70 (TypeScript).
- **Connection and selection ceilings (REC-01):**
  - **Refusal:** hub negotiation now answers HTTP 429 with a `CONNECTION_LIMIT_EXCEEDED` problem. A connection that slips past that check is closed with the same code.
  - **SDKs:** both raise a typed error, `MoavConnectionLimitException` (.NET) or `MoavConnectionLimitError` (TypeScript). An initial connect fails at once without retrying.
  - **Reconnect:** it keeps retrying with backoff, at least 1 s after a refusal, and callers waiting on it get the typed error.
  - **Tests:** added in Gateway.Tests, Client.Tests and `packages/client/test`, including runs against a real gateway.
- **History query and export permits (REC-01):** unchanged from round 1.
- **Shared fixtures (VAL-01, SDK-02):** a new TypeScript test reads the current-signal, current-report and schema fixtures, including the typed-read outcomes. The `cacheProvenance` cases are defined but no test in either language uses them yet.
- **Generated REST types (API-01):** the drift check in `npm test` passes.

**Results**

| Check | Result |
|---|---|
| Gateway.Tests | 310 passed, 2 skipped, three runs in a row |
| Client.Tests | 318 passed, 2 skipped |
| Contracts.Tests | 101 passed |
| `npm test` | 591 passed, 1 skipped (SDK); 59 passed (demo) |
| `dotnet format`, lint, format check | clean |

I also fixed a flaky recovery test I wrote in round 1. It could read the history position too early and replay the two baseline reports.

**Limits of the new behaviour**

- If two clients race for the last slot, the loser's `connect()` can succeed and then close with the typed error. That connection does not reconnect by itself.
- The SDKs treat any 429 at hub negotiation as the connection limit, including one from a proxy.
- The new error code is documented in `ErrorCodes.cs` only, because `docs/specification` isn't in my owned files.

The middleware is registered in `Composition/GatewayComposition.cs`, so `Program.cs` is unchanged.
