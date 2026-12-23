APPROVED

| ID | fixed? | test | notes |
|---|---|---|---|
| M1 | yes | review.test.ts: empty/missing/duplicate/substituted items; caller array edited mid-flight | Keys captured once, length plus multiplicity checked. Matches gateway (`Query` returns one state per requested stream, no dedup). rest.test fixture change is a legitimate correction (old `items: []` is now invalid). |
| M2 | yes | round5 duplicate within/across chunks, with fault and one Unsubscribe | Map keyed by stream, so the cap is the number of distinct requested streams. Cleared on completion and on terminate. Arrival order preserved. Cleanup-on-incomplete is covered only indirectly. |
| M3 | yes | review.test "shares disposal and retries..."; round3 updated | Concurrent calls share a promise. A failed disposal with `#unstopped` non-empty clears the cache and a later call retries. Success is cached. round3 change is the finding's required behaviour, not a weakening. |
| M4 | yes | review.test fake-timer test; fails without the fix (hub stays Connected) | See note 1. |
| M5 | yes | review.test sync-throw then retry with same ID | `invoke` is inside the try. A sync throw goes through the abandon and error-mapping path. `activeSubscriptionCount` is 0. |
| M6 | yes | subscription.test now expects fault+release; round3 pre-ack test swapped to a batch | The validator rejects `closed:false`, so the handle faults as a protocol error and is released. Closing gaps unchanged. Both test edits follow from the binding M1 contract. |
| M7 | yes | review.test x3 (revision/deployment/epoch); the epoch case would fail on old code | Epoch bump on every connect and reconnect, and `#isCurrentCatalog` gates installs. `#ensureDescriptors` re-loads when the epoch changes. 304 path is gated too. |
| L1 | yes | review.test abort/dispose inside a fetched page | Per-item disposal and abort checks before yield. |
| L2 | yes | review.test int32/uint32 x `3.0`/`1e2` over REST and SignalR | WeakSet token flag, checked only for int32/uint32. |

## Blockers
None.

## Notes (non-blocking)
1. **M4 retire-connection (checked closely).**
   - The timer arms only when the subscribe was cancelled before any ack and, 30s later, neither the invocation result nor an ack has arrived.
   - Any resolution, ack, or Unsubscribe confirmation goes through `#abandon`/`#releaseOnServer` to `#forget`, which clears the timer.
   - A subscribe invoke that gets no reply for 30s on a connection that was otherwise working is a fault, not normal operation. Dropping it interrupts that connection's other subscriptions, but only then. I don't consider it disproportionate.
   - It matches the existing precedent: an unconfirmed Unsubscribe stops the connection so the gateway releases everything. The finding itself proposed this fix, and the spec is silent.
   - Timers are cleared by `#closeAll` and `#forget`, and re-checked against the route and connection in the callback.
   - Less disruptive alternative: wire IDs are per-attempt nonces, so the user-facing ID could be freed immediately and the old wire route kept until the connection ends. The cost is a possibly orphaned gateway registration that counts against per-connection limits. Retiring the connection is the safer ownership choice.
   - Minor: the timer is not `unref`'d, so in Node an aborted, unresolved subscribe can keep the process alive up to 30s.
2. If the gateway's catalog revision ever changes within one session, `getCatalog` now returns the manifest without installing it, because it must match the connect-time revision. M1 ties the revision to the session, so this is fine. `queryCurrentSignals` still adopts a new revision.
3. Each connect or reconnect clears the descriptor and ETag caches even when the revision is unchanged, so one extra catalog fetch per reconnect.
4. A sync `invoke` throw combined with an already-aborted signal reports the mapped error rather than the abort reason. Cosmetic.
5. L2's flag is keyed on the parsed object identity. A copy or spread before validation would fail open. The current paths are covered by the tests.
6. No direct test for clearing snapshot storage on terminate. It is one line and low risk.
