NOTE: these findings come from a full review of main at 828ce0f. The Critical/High fixes (T-12/T-13) have since changed this code, so line numbers may have moved and some findings may already be fixed. Re-verify each finding against the current code first.

## Medium

### M1. Current-state responses can silently omit requested streams or repeat others

**`packages/client/src/client.ts:307–316,572–600`**

Request current state for streams A and B. A successful response containing `[A, A]` or `[]` passes validation because the SDK checks only whether each returned key belongs to the request.

The consumer cannot distinguish omitted streams from a valid authoritative response. The gateway's `LiveState.Capture` produces a state for every requested stream, including never-received streams.

The validator also rereads the caller's original array after asynchronous work. Changing the selection while the request is pending can cause a valid response to fail validation against a different selection.

**Minimal fix:** Capture normalized request keys once, use them for both transmission and validation, and compare returned key multiplicities with the captured request.

**Missing coverage:** Missing, duplicated and substituted result items, plus mutation of the caller's selection while awaiting the response.

### M2. Snapshot accumulation is unbounded and accepts duplicate stream states

**`packages/client/src/subscription.ts:200,527–547,589–599,651–670`**

After acknowledgement, a gateway repeatedly sending valid snapshot chunks for the same selected stream and boundary grows `#snapshotStates` indefinitely. Neither `bufferCapacity` nor the pre-acknowledgement staging bound applies.

If completion eventually arrives, duplicate states are returned as separate snapshot entries. If the subscription faults or closes before completion, the accumulated array remains retained by the handle.

**Minimal fix:** Track snapshot keys, reject repeated states, cap accumulation at the number of distinct requested streams, and clear incomplete snapshot storage during termination.

**Missing coverage:** `round5.test.ts` currently accepts two copies of the same stream across chunks. Add duplicate-state rejection, excessive initialization and incomplete-snapshot cleanup tests.

### M3. A failed initial disposal permanently prevents another transport-stop attempt

**`packages/client/src/client.ts:484–492,877–906,914–941`**

If the first `client.dispose()` encounters a rejected `stop()` while the transport remains connected, the SDK records the transport in `#unstopped` but permanently caches the rejected `#disposing` promise.

Even after the transport becomes stoppable, subsequent `dispose()` calls return that rejection. `disconnect()` is also unavailable because the client is disposed. The transport and its gateway registrations can remain active.

I reproduced a second disposal returning the original failure with the transport still `Connected`.

**Minimal fix:** Share an in-progress disposal, preserve the disposed state, and permit subsequent cleanup attempts when owned transports remain unstopped. Cache successful disposal permanently.

**Missing coverage:** `round3.test.ts` tests failed `disconnect()` followed by successful disposal. Add failed `dispose()` followed by another `dispose()`.

### M4. A cancelled subscribe can reserve its ID forever

**`packages/client/src/client.ts:397–415,968–984`**

Abort a pending subscription before any acknowledgement. If the connection remains healthy but neither the invocation result nor an acknowledgement arrives, the caller receives cancellation while the terminal handle remains in `#subscriptions`.

Subsequent attempts using the same ID fail with `DUPLICATE_SUBSCRIPTION`. Repeated cancellations with different IDs accumulate handles and invocation continuations until the connection ends.

**Minimal fix:** Bound the cleanup wait for cancelled, unconfirmed subscriptions. If ownership remains unresolved, retire the owning connection so the gateway releases any unknown registration before the ID becomes reusable.

**Missing coverage:** `round3.test.ts` covers an invocation that never resolves but eventually receives an accepted event. Add the case where neither arrives.

### M5. A synchronous transport invocation failure leaks the subscription reservation

**`packages/client/src/client.ts:397–419`**

An injected `HubConnectionLike.invoke` can throw synchronously, for example while serializing a request or checking its connection state. The SDK inserts the handle into `#subscriptions` before invoking the transport, but the invocation itself sits outside the `try` block.

The async subscribe call rejects while the handle remains registered locally. Reusing the ID fails, and `activeSubscriptionCount` stays inflated.

**Minimal fix:** Include invocation creation in the guarded operation and route synchronous failures through the same abandonment and error-mapping path as rejected promises.

**Missing coverage:** A fake hub whose `invoke` throws synchronously, followed by a successful retry using the same ID.

### M6. Delivery gaps marked `closed: false` leave a compromised subscription live

**`packages/client/src/subscription.ts:613–621`**  
**`packages/client/src/validate.ts:468–476`**

A matching `DeliveryGap` with a positive loss count and `closed: false` is recorded, but subsequent batches continue reaching consumers. A caller relying on `onError`, iterator termination or `closed` receives no recovery notification.

The binding M1 loss policy requires a closing gap and resubscription with a snapshot.

**Minimal fix:** Reject a non-closing gap as an M1 protocol violation and fault and release the handle. Continue treating a valid closing gap as gateway-confirmed removal.

**Missing coverage:** `subscription.test.ts` explicitly expects continued delivery after a non-closing gap. That expectation conflicts with the specified M1 contract.

### M7. An older catalog request can overwrite descriptors after reconnect

**`packages/client/src/client.ts:238–269,502–544,554–565,866–869`**

1. A catalog request for revision R1 remains outstanding.
2. The gateway restarts with R2.
3. Reconnect verification observes R2 and invalidates the old descriptors.
4. The delayed R1 response completes and installs its descriptors.
5. A new subscription sees a populated descriptor cache and skips fetching R2.

Observations from R2 subsequently bypass logical value validation and are counted as unverified, potentially for the rest of the connection.

**Minimal fix:** Associate descriptor loads and cache installation with the latest known deployment, revision and connection epoch. Discard superseded results and require a matching descriptor revision before considering the cache ready.

**Missing coverage:** `round4.test.ts` verifies sequential revision changes. Add an outstanding old catalog request completing after successful reconnect verification.

## Low

### L1. Paged iterators continue yielding descriptors after cancellation or disposal

**`packages/client/src/client.ts:627–641`**

Fetch a page containing several descriptors, consume the first, then abort the signal or dispose the client. `yield* page.items` continues returning the remaining descriptors without checking cancellation or lifetime. On the final page, iteration can even finish successfully.

**Minimal fix:** Yield descriptors individually, checking `throwIfAborted` and the client disposal state before each yield.

**Missing coverage:** Abort and disposal between items of an already fetched page.

### L2. Noncanonical integer tokens are normalized before representation validation

**`packages/client/src/json.ts:321–365`**  
**`packages/client/src/validate.ts:568–576`**

For an `int32` signal, raw JSON values `3.0` and `1e2` become JavaScript numbers `3` and `100`. `Number.isInteger` then accepts both. The gateway's `SignalValueValidator.cs:23–27` requires plain integer literals and explicitly rejects fraction and exponent forms.

**Minimal fix:** Retain sufficient numeric token information to distinguish plain integer literals during descriptor validation, or align both implementations on a single representation rule.

**Missing coverage:** Raw integral fraction and exponent tokens for `int32` and `uint32` through both REST and SignalR.

---

**Overall assessment — Not release-ready for M1.** The full source on local `main` (`828ce0f`) contains substantial defensive work, particularly around cancellation, exact numeric preservation and stale-envelope filtering. However, the unobserved exception paths, demonstrated delivery loss and reordering, reconnect ownership race, and gateway interoperability failures remain release blockers. Several existing tests also preserve behavior that conflicts with the binding wire decisions. I reviewed the complete SDK source, examined the test suite and gateway contracts, and reproduced the principal callback, ordering, reconnect and disposal failures with read-only, in-memory checks. I did not run the full integration suite or modify any files.
