APPROVED

| ID | fixed? | regression test | notes |
|---|---|---|---|
| C1 | yes | `hardening.test.ts` "observes async batch and error failures without delaying other callbacks" | `#invoke` observes thenables via `Promise.resolve(...).catch(report)`, used for both onBatch and onError. The test uses callbacks that reject after an await. Vitest fails on unhandled rejections, so the test fails without the fix. |
| C2 | yes | `hardening.test.ts` "isolates loggers that throw/reject during recovery and cleanup" | `safeLogger` wraps once and is passed to the REST transport, the hub factory and the handles. Async rejections are swallowed. The reconnect-verification promise now has a catch that drops and stops the connection. The test covers a protocol fault, a post-reconnect verification 503 and a failed release. It asserts the transport stops once and no rejection goes unhandled. |
| H1 | yes | "delivers accepted batches between snapshot completion and a same-turn closing gap" | `terminate` defers non-`closed` ends while a snapshot flush or callback drain is pending (`#pendingEnd`), then runs the end from `#finishPendingEnd`. The test asserts callback order, iterator contents and the final gap error. Without the fix the batch is cleared. |
| H2 | yes | "reserves deferred backlog before a newer batch satisfies an iterator" | Creating the iterator reserves and offers undelivered outbox entries as `shared`, so a newer batch cannot overtake them. Entries are not duplicated when the callback is removed. The test reproduces the finding's interleaving and expects 1 then 2. |
| H3 | yes | "ignores a previous transport release after reconnect (reject/malformed)" | Wire IDs are unique per attempt. `ownsRoute` also requires the route to still map to the handle, and `#closeAll` clears routes on interruption. The test delays Unsubscribe across a reconnect, reuses the public ID `repeat`, and asserts `stopCount` 0 and the new handle still live. |
| H4 | yes | "rejects a contradictory effective policy" (×4) and the updated subscription.test "rejects and releases an accepted result without a SubscriptionAck event" | The result fallback is gone. The call fails with a protocol error and is released once. `sameAcknowledgement` now compares the effective policy. In the policy test `autoAck` is off, so the event differs from the mutated result, which is a real contradiction. |
| H5 | yes | round4 VALID cases (decimal scale, `-0`, over-96-bit, float32 `3.4028235e38`) and "preserves lossless finite catalog bounds" | Matches the gateway regexes and `float.IsFinite((float)d)`. The decimal value is asserted preserved verbatim. |

## Blockers
None.

## Mapping check (wire ID to user ID)
- `#routes` is keyed by wire ID and `#subscriptions` by user ID. Both are set together in `subscribeSignals` and removed together in `#forget`, and both are cleared in `#closeAll`. I found no other deletion path, so no leak.
- Inbound payloads are rewritten to the user ID. The confirmation check uses the wire ID against the result and compares against the event ack with the user ID substituted.
- A gap-closed handle is forgotten right after the event because `#closedByGateway` is set before the deferred `terminate`. After a deferred end the route is already gone, so there is no stale routing.
- `unsubscribe`, `closeAll` and `dispose` use `terminate('closed')`, which is never deferred. A leftover `#pendingEnd` then no-ops on `isTerminal`.

## Existing tests modified
All legitimate; none weakens a check.
- round2, round6, protocol, and the subscription routing and ID tests only change the expected wire ID, which is now unique per attempt.
- The subscription.test fallback test is replaced by one that asserts the binding contract (the architecture.md decision on SubscriptionAck as an event). Before the change it asserted that a missing event was accepted.
- The three round4 decimal cases moved from INVALID to VALID. The gateway `InvariantDecimal` regex accepts them, and the findings require aligning with it.
- `FakeHub.autoAck` mirrors the gateway's event-before-completion order. It is off in the tests that need contradictions.

## Notes (non-blocking)
- `ExpectedRange.minimum` and `maximum` are now typed `number | LosslessNumber`. That is a public type change, and consumers that do arithmetic on them need a narrowing step. Worth a README or changelog line (the README did change).
- The decimal validator is now syntax-only, which matches the gateway. Decimals beyond .NET `System.Decimal` range or scale pass both sides, but downstream consumers of the string must not assume that range.
- The H4 policy test's `includeSnapshot:false` case could also be rejected for a different reason (a mismatch with the request). It still lands on the confirmation failure, but it is less pinpointed than the other three cases.
- A user-supplied `subscriptionId` can no longer be seen by the gateway. It is now purely client-side, and the gateway sees a UUID. Check that sdk.md or the README does not promise the user ID on the wire.
