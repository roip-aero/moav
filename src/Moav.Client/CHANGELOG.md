# Moav.Client changelog

## Unreleased

### Health, provider and diagnostics

- Added `GetSystemHealthAsync`, `GetProviderStatusAsync`, `GetSystemDiagnosticsAsync` and `SubscribeHealthAsync`, which
  returns an `IHealthSubscription`.
- `ICommunicationClient` gains these as default members that throw `NotSupportedException`, so existing implementations
  still compile. Override them to support health.
- `ActiveSubscriptionCount` now includes health subscriptions.

### Typed reads and cache

- **Behaviour change**. A current-state query whose value contradicts its declared type now throws
  `MoavValidationException` instead of `MoavConnectionException`. Invalid envelopes (session, stream count or identity)
  still throw `MoavConnectionException`.
- **Interface change for implementers**. `ICommunicationClient` gains current-report reads, schema retrieval, catalog
  search, strict report validation, typed reads and subscriptions, and `CreateSignalCache`.
- Added `SignalTypes` checked accessors, the `MoavValidationException` and `MoavResourceException` types and an
  `AddMoavClient` overload that takes an application-owned `HttpClient`.

### Packaging

- The NuGet package now includes a README.

### Subscription changes

- **Interface change for implementers**. Add a read-only `long Discontinuities` property to custom
  `ISignalSubscription` implementations and test doubles. It counts forward jumps between accepted
  batch sequences. For example, sequences 3, 7, 8 count as one discontinuity. The first batch sets
  the baseline. Check `DroppedBatches` for local buffer drops and `LostObservations` for gateway
  loss reports.
- Each subscribe attempt uses a fresh wire ID so delayed events cannot reach a replacement handle.
  The handle, acknowledgement, batches and delivery gaps retain the caller's ID. To match gateway
  logs, use `SubscriptionId` and `WireSubscriptionId` in SDK logs or `moav.subscription.id` and
  `moav.subscription.wire_id` on subscribe and unsubscribe activities from `Moav.Client`.
- A closing delivery gap faults the subscription with `DeliveryGapCode`, including during initialization.
  A non-closing gap records the loss, faults with `ProtocolErrorCode` and triggers release.
  Subscribe again with a snapshot after either gap.
- Malformed snapshots and live observations can now fault a subscription. Exceptions from
  `StatusChanged` handlers and logging providers no longer prevent notification or cleanup.

### Requests and connections

- Current-state queries reject mismatched streams, invalid observations and inconsistent value
  types with `MoavConnectionException`. Discovery rejects invalid or repeated cursors and checks
  cancellation and disposal before yielding each item.
- `RequestTimeout` and `ConnectTimeout` must be positive and at most 4,294,967,294 milliseconds
  or equal to `Timeout.InfiniteTimeSpan`. Longer finite settings fail validation. Long retry
  delays are split into timer-safe intervals.
- Pending sends stay on their original connection. Stale reconnect verification results cannot
  close a newer verified connection. Cancelling a wait for a shared connection leaves the attempt
  running and the SDK observes any subsequent failure.
