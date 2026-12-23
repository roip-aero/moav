APPROVED

### Review Summary

Task T-16 C# SDK follow-ups implementation has been reviewed against all acceptance criteria, architectural requirements, and specifications:

1. **Changelog**: `src/Moav.Client/CHANGELOG.md` has been created and comprehensively documents the new public `ISignalSubscription.Discontinuities` property, subscription wire ID handling, closing delivery gap faults, current-state query rejections, timeout bounds, and reconnect verification isolation.
2. **Correlation & Logging**: Log messages, scopes, and OpenTelemetry Activity tags across `CommunicationClient` correctly integrate both the caller-facing `SubscriptionId` and the gateway-side `WireId` (`moav.subscription.id` and `moav.subscription.wire_id`).
3. **SafeLogger Scope Forwarding**: `SafeLogger.BeginScope` now correctly forwards scope state to the inner logger and wraps the resulting disposable in `SafeScope` to ensure resilience against sink exceptions during both scope creation and disposal.
4. **Options Documentation**: `CommunicationClientOptions.RequestTimeout` and `ConnectTimeout` XML documentation correctly specify the upper bounds (4,294,967,294 milliseconds or `Timeout.InfiniteTimeSpan`).
5. **Deterministic M4 Regression Test**: Replaced the flaky GC-timing-dependent test in `TransportTests` with a robust test hook (`ConnectionFaultObservedForTests`) capturing task faults deterministically.
6. **Testing & Quality**: Added comprehensive unit tests in `HubFaultTests` verifying scope forwarding and sink exception isolation. All tests are deterministic, build cleanly with zero warnings, and follow project standards.
