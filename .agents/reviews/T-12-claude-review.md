APPROVED

## Update after the wire-ID length fix

All of C1 and H1-H7 remain fixed (table below). The earlier blocker is resolved.

1. **Wire ID length:** `SignalSubscription.WireId` is now `Guid.NewGuid().ToString("N")`, 32 characters, independent of the user ID. Nothing parses the user ID back out of it. `Route` looks up a new `wireRoutes` dictionary keyed by wire ID and still requires the same `HubConnection`.
2. **Mapping across reconnect, release and disposal:** `wireRoutes` is added at reservation (`TryAdd`). Every removal goes through `RemoveSubscription`, which removes both maps (7 call sites). The only direct `entries` mutations left are `entries.Clear()` paired with `wireRoutes.Clear()` on disposal. A stale `Unsubscribe` still carries its own old wire ID, so it cannot hit a replacement. The transport binding is unchanged. A retried reservation that loses `TryAdd` or `IsCurrent` is removed through `RemoveSubscription`.
3. **New test:** `SubscriptionTests.A_256_character_subscription_id_is_preserved_through_live_delivery` subscribes through the real Kestrel gateway with `new string('s', 256)`. It asserts that the handle, the ack and the delivered batch all carry the 256-character ID, and that the batch has observations.

Non-blocking notes from the first review still apply.

---
Original review (table):
| ID | fixed? | regression test | notes |
|---|---|---|---|
| C1 | yes | `HubFaultTests.A_throwing_status_handler_cannot_prevent_notification_or_cleanup` (now uses a `BrokenSink` logger that throws) | The log call is wrapped in its own try/catch, so neither a subscriber nor the sink can escape the pool callback. Without the fix the sink exception would be unhandled on a pool thread. The test is not process-isolated, but it does fail without the fix. |
| H1 | yes | `HubFaultTests.A_paused_send_cannot_cross_transports(Unsubscribe)` | Fixed two ways. (1) Each attempt has its own wire ID, so a stale `Unsubscribe(oldWire)` cannot match a replacement. (2) `OrderedEventsProtocol.Bind` aborts a send whose `ConnectionId` differs from the handle's `TransportId`. The test pauses after the epoch check, reconnects, re-subscribes with the same ID, resumes, and asserts 0 unsubscribe invocations and a flowing replacement. It would fail on main. |
| H2 | yes | same test, `SubscribeSignals` case | The send is bound to the transport and fails on a crossing. The test asserts 0 gateway registrations, a new wire ID, and a successful ID reuse. |
| H3 | yes | `LifecycleTests.A_stale_verification_failure_cannot_stop_a_verified_transport` (incompatible and 404 variants) | `OwnsVerification` (loop, hub, pending, transport, observed state) is now evaluated inside `BeginTearDown` under `gate`, atomically with the detach. `FailVerificationAsync` no longer fails `pending` outside the gate. The test pauses the failure path, completes a second reconnect, resumes, and asserts the client stays Connected and can subscribe. |
| H4 | yes | `SubscriptionHandleTests.Current_values_match_availability_and_discovered_type` (21 cases), plus `value` cases added to the existing nested-observation theory (latest, lastValid, batch) | The new `ObservationValidator` is applied to the snapshot, the live batch and the REST current query. The REST query calls the validator on both `Latest` and `LastValid`. The descriptor cache is filled from catalog, signal and page reads. Availability/value consistency is enforced for every signal. Type checks run only when a descriptor is known (graceful degradation). Explicit null versus omitted is covered. |
| H5 | yes | `HubFaultTests.A_malformed_batch_cannot_leave_a_live_handle` (numeric `batchSequence`, bad timestamp) | `TryParseMessage` detects an `InvocationBindingFailureMessage` for an SDK target and extracts the `subscriptionId` from the raw frame. It faults the routed handle with a protocol error. If the ID cannot be established it throws `InvalidDataException`, which drops the connection. The test goes through the real SignalR JSON protocol. |
| H6 | yes | `SubscriptionHandleTests.Envelopes_that_do_not_match_...` (extended with `Discontinuities == 1`, `DroppedBatches == 0`) | The forward-gap counter is new and separate from drops and loss. It adds a member to the public `ISignalSubscription` (see notes). |
| H7 | yes | `HubFaultTests.A_closing_gap_during_initialization_survives_interruption` | `ApplyGap` now terminates with the gap exception under the same lock that records the gap, so `Interrupt` can no longer win `SnapshotReady`. Subscribe also rethrows the recorded closing gap. The test injects a gap followed by an `Interrupt` in the snapshot wait, which fails on main. |

**Wire-ID mapping (check a).** A wire ID is a 32-hex nonce plus the user ID. `Route` strips the nonce, looks up `entries[userId]`, and requires `WireId` equality and the same `HubConnection`. This is sound across reconnect, release and disposal. Inbound envelopes are rewritten to the user ID before they reach the handle. The `Unsubscribe` release uses the wire ID. A release that crosses a transport fails with `MoavConnectionException` and exits on the epoch check. I found no leak or race there. The new lock nesting (`ApplyGap` calls `OnGatewayClosedSubscription` under the handle's `sync`) has precedent in `ApplyBatch`'s overflow path. `Lock` is reentrant, and `gate` is never held while waiting for `sync`.

**Existing tests (check b).** Only hook signatures changed (`SnapshotWaitForTests` now takes the handle). One test was strengthened (`BrokenSink`). No test was deleted or weakened.

