APPROVED

All acceptance criteria, architecture rules (`architecture.md`), goal requirements (`GOAL.md`), and specification guidelines (`sdk.md`, ADR-008, ADR-010) for Task T-08 (M1 C# SDK `Moav.Client`) are fully met.

### Summary of Verification
- **Architecture & Dependencies**: `Moav.Client` correctly references `Moav.Contracts` only, with no static/global mutable state, supporting injected `HttpClient` and `ILogger`.
- **API Surface & Client Features**: Complete implementation of `ICommunicationClient` and `ISignalSubscription`, covering REST discovery, current queries, `ConnectAsync` (with compatibility checks and shared concurrent attempts), robust connection/reconnection retry logic with backoff and `Retry-After`, live signal subscriptions with bounded buffering (`DropOldest` and `Fault` overflow policies), delivery gap handling, `UnsubscribeAsync`, `DisconnectAsync`, and idempotent `DisposeAsync` preventing reuse.
- **Testing & Leak Prevention**: Comprehensive unit and integration test suite (`DiscoveryTests`, `SubscriptionTests`, `LifecycleTests`, `DeliveryGapTests`, `HubFaultTests`, `SubscriptionHandleTests`, `TransportTests`) running against a real local Kestrel gateway using the `a-overview` fixture. Gateway probe verifications confirm zero leaked subscriptions or resources after disposal.
- **Cancellation**: Cancellation tokens are correctly propagated and honored across all asynchronous operations.

### Notes (non-blocking)
- TypeScript SDK REST code-generation (`packages/client`) is intentionally deferred per project decisions until OpenAPI specifications are published in a subsequent milestone.
