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

