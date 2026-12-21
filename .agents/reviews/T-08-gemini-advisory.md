APPROVED

### Summary of Review

- **Architecture & Dependencies**: `Moav.Client` references `Moav.Contracts` only, with no upstream application or domain dependencies. It avoids global mutable state, copies configuration options on construction to prevent external mutation, and supports optional injected `HttpClient` (with correct non-disposal semantics) and `ILogger`.
- **Core Functionality**:
  - **REST Discovery & Queries**: Implements `GetSystemInfoAsync`, `GetCatalogAsync` (with ETag/304 conditional caching), paginated `GetSignalsAsync`, `GetEntitiesAsync`, `GetReportsAsync` and their `IAsyncEnumerable` counterparts, single-item lookups, and `QueryCurrentSignalsAsync`.
  - **Connection & Compatibility**: `ConnectAsync` validates API compatibility (`SystemInfo.ApiVersion`), shares concurrent connection attempts, and handles transient failures with jittered exponential backoff, `Retry-After` header respect, and connect timeouts.
  - **Subscriptions & Handles**: `SubscribeSignalsAsync` returns `ISignalSubscription` handles supporting snapshots, bounded buffers with both `DropOldest` and `Fault` overflow policies, protocol validation against ack events, delivery gap tracking, and asynchronous enumeration (`ReadAllAsync`).
  - **Lifecycle & Cleanup**: `UnsubscribeAsync`, `DisconnectAsync`, and idempotent `DisposeAsync` properly cancel tasks, release subscriptions on the gateway, dispose owned transports, and prevent post-disposal reuse with `ObjectDisposedException`.
- **Testing & Verification**: The test suite (`DiscoveryTests`, `SubscriptionTests`, `LifecycleTests`, `SubscriptionHandleTests`, `TransportTests`) runs against a real local Kestrel gateway (`KestrelGateway` via `WebApplicationFactory` on loopback) using the `a-overview` fixture. `GatewayProbe` verifies zero leaked subscriptions (registry counts reach zero after dispose).
- **Cancellation & Robustness**: Cancellation tokens are correctly checked and honored across all async methods, iteration loops, and backoff delays.
- **Spec & ADR Compliance**: Fully aligned with `docs/specification/sdk.md`, ADR-008, ADR-010, and all orchestrator binding decisions.
