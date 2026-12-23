APPROVED

| ID | fixed? | test | notes |
|----|--------|------|-------|
| M1 | yes | `SubscriptionHandleTests.A_non_closing_gap_is_counted_and_faults_the_handle` (inverted); `HubFaultTests.A_non_closing_gap_releases_the_registration_even_if_logging_fails` | A matching non-closing gap now goes through `OnProtocolViolation` (fault plus release) under the same lock as the closing path. Justified: architecture.md says a gap is always `closed=true`, and the gateway only emits `Closed: true`. The old test was inverted, not deleted. LostObservations and LastDeliveryGap are still recorded. |
| M2 | yes | `TransportTests.Current_state_requires_the_requested_streams_and_consistent_observations` (8 cases) | Checks the session, item count, per-entry key multiset (duplicates allowed), and the nested session, stream and value of `Latest` and `LastValid`. The gateway's `Capture` returns one state per request entry, so the strict count is correct. Existing tests that used `items: []` were changed to one item, which is required by the new contract. |
| M3 | yes | `LifecycleTests.Reconnect_verification_resolves_after_a_long_retry_or_timer_failure` (2 cases) | `ReconnectPolicy.DelayAsync` chunks waits to `MaxTimerDelay`; the test asserts each timer is within range and the 60-day total elapses. The verify loop's generic catch now fails the pending verification for unexpected exceptions. `OperationCanceledException` is swallowed only when `loop` was cancelled. The retry filter is now limited to Moav and HTTP exceptions. REST timeouts surface as `MoavConnectionException`, so they still retry. |
| M4 | yes | `TransportTests.Abandoned_connection_failure_is_observed_after_all_waiters_cancel` | A `ContinueWith(OnlyOnFaulted)` observes the shared attempt. The GC-based test is slightly nondeterministic by nature, but it fails without the observer. |
| M5 | yes | `BrokenSink` now throws on every Warning. Used in the overflow test, the unsubscribe-retry test and the new gap test. | `SafeLogger` wraps the injected logger, so all lifecycle log calls are non-throwing, and cleanup scheduling no longer depends on logging. The tests assert that registrations, interested streams and delivery loops return to zero. |
| M6 | yes | `TransportTests.Enumeration_rejects_invalid_cursors` (null, empty, repeat, cycle, extra) | `hasMore` without a cursor, a non-advancing cursor, a cycle, and a cursor with `hasMore=false` all throw `MoavConnectionException`. The gateway's `PageCursor` already emits `nextCursor` only when `hasMore`, so valid servers are unaffected. |
| M7 | yes | `SubscriptionHandleTests.A_null_snapshot_state_faults_even_after_all_states_arrive` (before and after completion) | A null element sets `violation`, and `OnSnapshot` then reports it through the normal fault and release path. |
| L1 | yes | `TransportTests.Enumeration_checks_cancellation_or_disposal_before_every_item` (dispose case added; the cancellation case is kept) | `ThrowIfDisposed()` runs before each yield. |
| L2 | yes | `TransportTests.Options_enforce_timer_limits` | A finite timeout above `uint.MaxValue-1` ms (about 49.7 days) is rejected at construction. The maximum and infinite values are accepted. This is a stricter option validation, but it replaces a latent runtime `ArgumentOutOfRangeException`, so I consider it justified. |

## Blockers
None.

- (a) The per-attempt nonce wire IDs, reconnect ownership (`OwnsVerification`), release and disposal paths are untouched. The new code runs under the existing locks.
- (b) No test was deleted. The only changed assertions are the inverted M1 test and the `Assert.Empty` to `Assert.Single` change forced by the M2 count contract.
- (c) The M1 and L2 behaviour changes are justified above.

## Notes (non-blocking)
- `SafeLogger.BeginScope` returns null, so scopes from the caller's logger are no longer forwarded. It should delegate to `sink.BeginScope` inside a try block.
- `BrokenSink` now throws on every Warning instead of only the "Synthetic callback failure" message. That is broader, not weaker, but other tests using it now also exercise logger failure.
- The options XML docs for `RequestTimeout` and `ConnectTimeout` do not mention the new upper bound.
- The M4 test depends on GC and finalization timing, which is acceptable but could flake under unusual runtimes.
