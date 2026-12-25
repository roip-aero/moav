# @moav/client changelog

## Unreleased

### T-84

- Added `getSystemHealth`, `getProviderStatus` and `getSystemDiagnostics` with runtime validation, and
  `subscribeHealth`, which returns a `HealthSubscription` with `unsubscribe` and `dispose`.
- Added the `SystemHealth`, `ProviderStatus`, `SystemDiagnostics` and related types and their validators.
- `activeSubscriptionCount` now includes health subscriptions.

### T-70

- Added current-report queries, lazy schema retrieval, descriptor lookup and search, selector-based stream resolution,
  typed reads and typed subscriptions, strict Draft 2020-12 validation (`compileSchema`) and an optional bounded
  subscribed cache.
- **Behaviour change.** After a `historicalBackfill` reconnect, a handle that asked for a snapshot gets one again:
  `handle.snapshot` holds the gateway's current state. It previously resolved empty.

### T-68

- The package now ships this changelog. It no longer ships declaration maps (`.d.ts.map`), which pointed at sources
  outside the package. JavaScript source maps still embed their sources.

### T-17

- `onConnectionStateChange(listener)` returns a function that removes the listener. Subscription diagnostics include
  both the caller's ID and the wire UUID.
- Cancelling before acknowledgement frees the caller's ID immediately and removes the handle from
  `activeSubscriptionCount`. This supersedes the T-15 timeout. Only the wire route waits for a late reply or disconnect.
- REST timeouts and retry delays no longer keep Node running. Reconnect can reuse descriptors for the same adapter and revision.

### T-15

- Current queries capture the requested streams and reject missing, extra or substituted results. Snapshots reject
  duplicate states. A delivery gap with `closed: false` faults the handle in M1.
- Paged iterators check cancellation and disposal between items. Retry `dispose()` after a transport stop fails.
  A synchronous subscribe failure releases the local ID. T-15 originally stopped the connection after 30 seconds
  without confirmation of a cancelled subscribe.
- Older catalog responses cannot overwrite descriptors after reconnect. Integer signals (`int32`, `uint32`) reject
  fraction and exponent tokens even when their values are integral.

### T-13

- **Type change.** `ExpectedRange.minimum` and `.maximum` remain optional. Each now accepts
  `number | LosslessNumber` instead of just `number`. Check for `undefined` first, then use
  `isLosslessNumber(bound)` and read `bound.value` for the exact text before doing arithmetic.
- Float32 validation checks finiteness after conversion. Decimal strings preserve every digit without a precision,
  scale or magnitude cap.
- Each subscribe attempt uses a fresh wire UUID. Public events and handles retain the caller's ID. A successful
  invocation requires a matching acknowledgement event. Old unsubscribe failures cannot interrupt a new connection.
- Callback and logger errors are isolated. Buffered batches stay in arrival order when switching from callbacks
  to iteration. A closing gap preserves valid batches queued after snapshot completion.
