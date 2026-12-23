# Moav.Client — full code review

Reviewed `main` at `828ce0fa655df5278aa0e8a3a5ff84b2d10a1ae5`, including the complete SDK source, client tests, shared contracts, and relevant gateway implementation. Static review only. No files edited or tests executed.

## Critical

### C1. An exception from the logging provider can terminate the host

**Location:** `src/Moav.Client/Internal/SignalSubscription.cs:466–483`

**Failure scenario:** A `StatusChanged` subscriber throws during subscription termination. The SDK catches the exception and calls `LogStatusHandlerFailure`. If the injected logger also throws, for example because a logging sink has failed, that second exception escapes the `ThreadPool.QueueUserWorkItem` callback. An unhandled exception on a thread-pool thread can terminate the entire process.

**Minimal fix:** Make logging inside the callback exception handler non-throwing. Ensure the outermost thread-pool callback cannot propagate an exception from either a subscriber or the logging provider.

**Missing coverage:** `HubFaultTests.A_throwing_status_handler_cannot_prevent_notification_or_cleanup` exercises a throwing subscriber with a functioning logger. Test both throwing together, preferably in an isolated process.

## High

### H1. An old unsubscribe can silently remove a replacement subscription after reconnect

**Location:** `src/Moav.Client/CommunicationClient.cs:886–897, 1374–1387`

**Failure scenario:**

1. Subscription `s` is disposed. Its release worker takes the registration and passes the connection-state and epoch checks at line 886.
2. The worker is suspended immediately before invoking `Unsubscribe`.
3. SignalR reconnects using the same `HubConnection` object.
4. Verification removes the old entry because `InvocationSettled` is complete. It does not wait for the release worker.
5. A caller successfully subscribes with ID `s` on the new transport.
6. The old worker resumes and invokes `Unsubscribe("s")` on that transport.

The gateway removes the replacement registration. Its SDK handle remains `Live`, but observations stop arriving. The gateway identifies registrations by connection ID and subscription ID alone.

**Minimal fix:** Keep the ID reserved until any outstanding release worker has settled, including during reconnect retirement. Ensure an unsubscribe cannot migrate to a different transport generation.

**Missing coverage:** The delayed snapshot and reservation-reconnect tests cover adjacent interleavings. Add a barrier immediately after the release epoch check, reconnect, attempt reuse, and verify the replacement continues receiving batches.

### H2. A subscribe can register on a new transport after its handle has already been retired

**Location:** `src/Moav.Client/CommunicationClient.cs:573–589, 651–658, 1374–1387, 1652–1657`

**Failure scenario:**

1. A subscribe reserves ID `s` and passes `IsCurrent`.
2. Execution pauses before `InvokeAsync`.
3. SignalR reconnects. Verification faults the pending old handle and schedules its cleanup.
4. The original subscribe resumes against the same `HubConnection`, now attached to the new transport.
5. The gateway accepts and registers `s`. The retired handle ignores the acknowledgement.
6. The subscribe fails locally. `MarkIfPossiblyRegistered` declines to mark the registration because the handle belongs to the previous epoch.

Cleanup consequently performs no unsubscribe. The gateway retains an orphaned registration, consumes stream capacity, and rejects subsequent reuse of `s`.

**Minimal fix:** Bind subscription sends to the verified transport generation. If an invocation crosses generations, retain exclusive ownership of the ID and reconcile any registration created on the new transport before releasing it.

**Missing coverage:** Add a deterministic pause between `IsCurrent` and the actual invocation. Reconnect, resume, and assert zero orphaned gateway registrations and successful ID reuse.

### H3. A stale incompatibility result can disconnect a newer compatible transport

**Location:** `src/Moav.Client/CommunicationClient.cs:1351–1355, 1409–1419, 1455–1477, 1563–1582`

**Failure scenario:** Reconnect verification A receives an incompatible API version or permanent REST error. Before its failure is applied, another loss and reconnect establish transport B. The failure path checks `verifyLoop` separately from teardown, and teardown checks only the `HubConnection` reference, which SignalR reuses.

If reconciliation switches transports between those operations, or the new transport is already connected while its callbacks are delayed, A's failure tears down B and can leave the client `Incompatible` despite B being compatible.

**Minimal fix:** Apply the transport ID, observed connection state, verification identity and loop ownership checks used by successful verification atomically with detachment on the failure path.

**Missing coverage:** `LifecycleTests.A_verification_superseded_by_another_loss_never_authorizes_the_next_connection` exercises stale success. Add the corresponding stale incompatibility and permanent-error cases.

### H4. Dynamic observation values bypass representation and availability validation

**Location:** `src/Moav.Client/Internal/SignalSubscription.cs:530–533, 557–560, 621–629` and `src/Moav.Client/CommunicationClient.cs:245–250`

**Failure scenario:** A gateway returns an otherwise matching observation with any of these representations:

- `availability: "present"` with an omitted or null value.
- `availability: "absent"` with a populated value.
- A JSON number for a signal whose known descriptor declares `Int64`, `UInt64` or `Decimal`.
- A string for an `Int32` signal or an undeclared enum symbol.

The SDK accepts these observations into snapshots, live batches, and current-state results. `SignalObservation.Value` is a nullable `JsonElement`, so deserialization alone does not enforce these invariants. The converter protecting ingestion sequences does not protect dynamic signal values.

This violates default representation validation in `sdk.md` and the value semantics in `contracts.md`.

**Minimal fix:** Share an observation validator across REST, snapshots and batches. Enforce availability/value consistency universally and logical representation, range and precision whenever the descriptor is known. Fault invalid subscriptions before publishing the offending data.

**Missing coverage:** Existing nested-observation tests exercise session, stream and sequence checks. Add raw-wire tests for contradictory availability, numeric strings, out-of-range values, invalid enum members and explicit null versus omission.

### H5. Malformed SignalR events can disappear without faulting the subscription

**Location:** `src/Moav.Client/Internal/OrderedEventsProtocol.cs:31–39` and `src/Moav.Client/CommunicationClient.cs:1141–1153`

**Failure scenario:** A live subscription receives a `SignalBatch` whose `batchSequence` is a JSON number instead of the required decimal string, or whose observation contains an invalid timestamp. SignalR's JSON protocol produces an invocation-binding failure. The wrapper handles only successfully bound `InvocationMessage` instances.

The SDK's typed handler never receives the event. The subscription can remain `Live` indefinitely, with no subscription failure, discarded-event count or loss notification.

**Minimal fix:** Detect binding failures for SDK event targets in the protocol wrapper. Fault the affected subscription when its identity can be established reliably. Otherwise fail the connection so every affected consumer receives an explicit interruption.

**Missing coverage:** The current handle tests construct already-deserialized contract objects. Inject malformed JSON through the real SignalR protocol and verify that a healthy-looking handle cannot survive silent data loss.

### H6. Forward batch-sequence gaps are accepted without recording a discontinuity

**Location:** `src/Moav.Client/Internal/SignalSubscription.cs:615–629`

**Failure scenario:** A subscription receives batches `1` and `4` in the same generation and revision. Both are delivered. The SDK advances `lastBatchSequence` to `4`, with no indication that batches `2` and `3` were missed.

`DroppedBatches`, `DiscardedEvents` and `LostObservations` can all remain zero. This defeats the explicit requirement in `api.md` to track batch discontinuities per generation.

**Minimal fix:** Track forward discontinuities separately from local buffer drops and gateway-reported observation loss. Expose the count on `ISignalSubscription`, matching the TypeScript SDK. Do not infer observation loss counts from missing batch numbers.

**Missing coverage:** `SubscriptionHandleTests.Envelopes_that_do_not_match_the_accepted_acknowledgement_are_discarded_and_counted` already delivers sequences `1` and `4`. Extend it to assert discontinuity reporting and distinguish it from duplicate batches and global ingestion-sequence gaps.

### H7. A closing delivery gap received during initialization can be reported as a generic connection failure

**Location:** `src/Moav.Client/CommunicationClient.cs:502–513, 651–677` and `src/Moav.Client/Internal/SignalSubscription.cs:414–438`

**Failure scenario:** The gateway overflows during snapshot initialization and sends a closing `DeliveryGap` before the subscribe operation has finished. `OnGatewayClosedSubscription` correctly creates a `MoavSubscriptionException` carrying the gap. If reconnect interruption has already completed `SnapshotReady` with a connection error, subsequent termination cannot replace that task's exception.

The pending subscriber can receive only the connection error, losing the gateway's explicit loss details.

**Minimal fix:** Preserve a recorded closing gap as the authoritative subscription failure when completing pending initialization, and ensure the initiating caller can retrieve its loss details.

**Missing coverage:** `DeliveryGapTests` exercises a returned live-only handle. Add snapshot-initialization overflow with concurrent connection interruption and verify the observed failure and cleanup.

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

## Overall assessment

**I would not release this SDK for M1 yet.** The existing tests cover many difficult lifecycle interleavings, but the remaining transport-generation races can silently stop a valid replacement subscription or leave an orphaned gateway registration. Those are release blockers even with a perfectly conforming gateway. The exception boundary around thread-pool notifications, malformed-event handling, observation representation validation and batch-discontinuity reporting also need strengthening. I would require deterministic regression tests for the reconnect races, raw-wire validation tests, and gateway-side zero-registration assertions before signing off.