APPROVED

Task T-20 (Gateway follow-ups) is fully implemented, adheres to all architecture specifications, ADRs, and SDK contracts, and is accompanied by comprehensive regression tests covering every behavioral fix.

### Summary of Verified Fixes
1. **Subscription Acceptance on Faulted Providers**: `GatewayRuntime.AcceptsSubscriptions` strictly requires `RuntimeStatus.Ready`, rejecting new subscriptions when `Faulted` with `ErrorCodes.ProviderUnavailable`.
2. **Shutdown Initialization Tracking & Awaiting**: `SubscriptionDispatcher` links ack/snapshot initialization to registration cancellation tokens and `CloseAllAsync` awaits active initialization tasks (`initializing.Keys`).
3. **Shutdown Deadline Bounding**: `ProviderHostedService` bounds provider stop, release, and dispose operations with the 15-second shutdown timeout (`DefaultShutdownTimeout`).
4. **Idempotent `StopAsync`**: `ProviderHostedService.StopAsync` uses thread-safe synchronization (`stopGate`, `stopTask`) to ensure multiple calls (such as in test runners / WebApplicationFactory) are safe and do not throw `ObjectDisposedException`.
5. **REST Descriptor Search**: Catalog endpoints (`/reports`, `/signals`, `/entities`) support the spec search parameter (`search`), filtering case-insensitively across relevant descriptor fields before paging.
6. **SignalR HubException Log Level**: `GatewayLoggerFactory` intercepts `HubException` errors at LogLevel.Error and reroutes them to Information level, keeping deliberate request rejections out of server error logs.
7. **Testing**: All regression tests (`DispatcherRaceTests`, `ShutdownTests`, `RestApiTests`) verify the respective behavioral fixes.
