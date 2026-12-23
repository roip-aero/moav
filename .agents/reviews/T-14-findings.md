NOTE: these findings come from a full review of main at 828ce0f. The Critical/High fixes (T-12/T-13) have since changed this code, so line numbers may have moved and some findings may already be fixed. Re-verify each finding against the current code first.

## Medium

### M1. A non-closing delivery gap leaves the handle live despite the M1 contract

**Location:** `src/Moav.Client/Internal/SignalSubscription.cs:638–647` and `src/Moav.Client/CommunicationClient.cs:523–527`

**Failure scenario:** A matching `DeliveryGap` arrives with `closed: false`. The SDK records the loss and continues delivering observations on the same handle. M1 requires closure and resubscription after a delivery gap. The consumer can therefore continue using incomplete state without reinitialization.

**Minimal fix:** Treat a non-closing gap as an unsupported protocol violation for M1. Fault and actively release the registration because the gateway has not confirmed closure.

**Missing coverage:** `SubscriptionHandleTests.A_non_closing_gap_is_counted_and_the_handle_stays_live` explicitly asserts the conflicting behavior. Replace that expectation with the M1 terminal behavior.

### M2. REST current-state results are not checked against the requested streams

**Location:** `src/Moav.Client/CommunicationClient.cs:245–250` and `src/Moav.Client/Internal/RestTransport.cs:108–115`

**Failure scenario:** A caller requests stream `{providerId: "p", entityId: "a", signalId: "x"}`. The response contains a state for entity `b`, or a state for entity `a` whose `Latest` belongs to entity `b` or another gateway session. The SDK returns it as authoritative current state.

The subscription path contains nested identity checks, but the REST path returns the deserialized result directly.

**Minimal fix:** Validate returned stream identities against the requested selection, check completeness according to the current-query contract, and validate nested observation identities and session consistency.

**Missing coverage:** `DiscoveryTests.The_current_query_returns_typed_state_for_every_requested_stream` verifies the valid fixture response. Add mismatched entity, provider, session, missing-state and unexpected-state responses through `FakeHandler`.

### M3. An oversized `Retry-After` can permanently strand reconnect verification

**Location:** `src/Moav.Client/CommunicationClient.cs:1083–1087, 1285, 1402–1430`

**Failure scenario:** During reconnect verification, `/system/info` responds with HTTP 503 and `Retry-After: 5184000` (60 days). `RetryDelay` returns that duration. The system timer used by `Task.Delay` cannot schedule that interval in one operation and throws `ArgumentOutOfRangeException`.

The verification task is fire-and-forget. Its exception escapes the existing catches, and `finally` clears `verifyLoop` without resolving the pending verification. The client remains `Reconnecting`; subsequent connection and subscription attempts time out.

**Minimal fix:** Schedule long server-directed waits in supported cancellable chunks. Ensure every unexpected verification failure resolves the pending verification and is observed.

**Missing coverage:** Existing retry tests cover delays exceeding a caller budget. Add automatic reconnect verification with a valid delay exceeding the timer's supported range.

### M4. Cancelling every connect waiter can leave an unobserved connection-attempt exception

**Location:** `src/Moav.Client/CommunicationClient.cs:296–306, 313–320, 990–1018`

**Failure scenario:** The only caller starts `ConnectAsync` and cancels its token while the shared attempt continues. The caller's `WaitAsync` exits. The underlying attempt subsequently fails with incompatibility, a permanent gateway error or a connection timeout. Its `finally` clears `attempt`, and no remaining caller observes the faulted task.

This can raise `TaskScheduler.UnobservedTaskException` after garbage collection. Modern .NET normally suppresses termination for such faults, but the SDK still leaks an exception into the host's global exception handling.

**Minimal fix:** Attach a fault-observing continuation when creating the shared attempt, independently of caller waits, following the existing pattern for subscription completion tasks.

**Missing coverage:** Cancel all initial connection waiters, subsequently fail the underlying attempt, and verify its exception is observed.

### M5. Logging failures can prevent registration cleanup or falsely complete a release

**Location:** `src/Moav.Client/CommunicationClient.cs:494–497, 523–527, 699–704, 900–926`

**Failure scenario:** A subscription overflows under the `Fault` policy. The client closes the handle and logs the overflow before starting release. If the injected logger throws, `StartRelease` is skipped, leaving a terminal entry and gateway registration.

A second path occurs when an unsubscribe fails transiently and `LogReleaseFailed` throws. The release worker executes its `finally`, removes the entry and completes the cleanup task successfully, although the gateway registration remains.

**Minimal fix:** Make diagnostic logging non-throwing on lifecycle paths. Guarantee cleanup scheduling independently of logging, and complete a release successfully only after confirmation or termination of its owning transport.

**Missing coverage:** Inject a logger that throws selectively during overflow, gap handling and unsubscribe retry. Assert gateway registrations, interested streams and delivery loops all return to zero.

### M6. Invalid pagination metadata silently truncates discovery or causes endless enumeration

**Location:** `src/Moav.Client/CommunicationClient.cs:1675–1698`

**Failure scenario:** A gateway returns `hasMore: true` and `nextCursor: null`. The iterator yields the current page and exits successfully, presenting an incomplete catalog. A gateway repeatedly returning the same non-null cursor causes repeated requests and duplicate descriptors until cancellation.

**Minimal fix:** Reject inconsistent pagination metadata and detect non-advancing or repeated cursors. Surface an explicit protocol or connection exception.

**Missing coverage:** Discovery tests cover valid pagination and cancellation. Add missing, empty and repeating cursor responses.

### M7. A malformed snapshot containing a null state bypasses protocol-error handling

**Location:** `src/Moav.Client/Internal/SignalSubscription.cs:549–553`

**Failure scenario:** A snapshot chunk contains `states: [null]`. Nullable-reference enforcement in `System.Text.Json` does not validate collection elements. The SDK dereferences `state.ProviderId`, throwing `NullReferenceException` inside the SignalR callback.

The normal protocol-violation path is skipped. Depending on subsequent events, the caller receives an unrelated timeout or a missing-state error. If all required states have already arrived, the malformed chunk can be ignored and initialization can still succeed.

**Minimal fix:** Validate every snapshot element for null before dereferencing it and route the violation through the normal subscription fault and release path.

**Missing coverage:** Add null elements to snapshot chunks both before and after all required states have arrived.

## Low

### L1. Discovery enumeration continues yielding buffered items after client disposal

**Location:** `src/Moav.Client/CommunicationClient.cs:1684–1694`

**Failure scenario:** An entity page contains two items. The consumer reads the first, awaits `client.DisposeAsync()`, then calls `MoveNextAsync` again. The second item is returned because disposal is checked only when enumeration starts and when another page is requested.

This conflicts with the client contract that disposal prevents reuse.

**Minimal fix:** Check `ThrowIfDisposed()` before yielding each buffered descriptor, alongside the existing cancellation check.

**Missing coverage:** Extend `TransportTests.Enumeration_checks_cancellation_before_every_item` with an equivalent disposal case.

### L2. Timeout options accept durations that fail when the SDK constructs its timers

**Location:** `src/Moav.Client/CommunicationClientOptions.cs:72–79` and `src/Moav.Client/CommunicationClient.cs:560, 811, 959`

**Failure scenario:** A caller configures `RequestTimeout` or `ConnectTimeout` to 60 days using the default system clock. Validation succeeds. A subsequent operation attempts to construct a `CancellationTokenSource` with an unsupported timer interval and fails with `ArgumentOutOfRangeException`.

**Minimal fix:** Validate finite timeout values against the supported timer range at construction, or implement long deadlines using supported timer intervals.

**Missing coverage:** Extend the options validation tests with maximum supported, just-over-maximum and infinite durations.

