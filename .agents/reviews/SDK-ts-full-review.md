## Critical

### C1. Rejected async callbacks can terminate the Node host

**`packages/client/src/subscription.ts:683–688,900–905`**

Both `onBatch` and `onError` invoke consumer callbacks inside synchronous `try/catch` blocks. TypeScript permits an async function wherever a `void` callback is expected.

```ts
handle.onBatch(async batch => {
  await persist(batch); // rejects
});
```

The returned promise is discarded. Its rejection escapes the subscription's error handling and can terminate Node under its default unhandled-rejection behavior. The same applies to an async `onError` callback during reconnect or fault handling.

I reproduced the unhandled rejection with the repository's fake hub.

**Minimal fix:** Observe callback return values with `Promise.resolve(result).catch(...)`, retaining synchronous exception handling and existing delivery ordering.

**Missing coverage:** Rejecting async batch and error callbacks, including rejection after an `await`. Existing callback tests concentrate on synchronous delivery and reentrancy.

### C2. Logger failures escape detached work and prevent mandatory cleanup

**`packages/client/src/client.ts:787,846–852,1027–1037`**  
**`packages/client/src/subscription.ts:584–585,615–620,687,904`**  
**`packages/client/src/hub.ts:130–146`**

A configured logger is invoked directly throughout the SDK.

Concrete failure paths include:

- After reconnect, `/system/info` fails transiently. `logger.warn` throws inside `#verifyAfterReconnect`. Its detached promise rejects unobserved, verification stops, and callers awaiting `connect()` remain pending.
- An unsubscribe fails on a healthy connection. `logger.warn` throws before `#dropConnection` and `#stopTransport`. The `finally` block forgets the handle, leaving its gateway registration potentially active.
- A malformed observation reaches `#guard`. A throwing error logger prevents `fault()` from executing.

Async logger methods also produce unobserved rejections.

**Minimal fix:** Wrap the supplied logger once in a nonthrowing adapter that observes returned promises. Give detached verification work a final rejection handler that settles the connection state and waiters.

**Missing coverage:** Throwing and asynchronously rejecting loggers during verification, protocol faults, delivery gaps and failed release.

## High

### H1. Snapshot completion followed by a closing gap silently discards valid live batches

**`packages/client/src/subscription.ts:500–505,596–609,613–621,657–660`**

Consider a snapshot subscription receiving these events in one SignalR receive cycle:

1. `SnapshotComplete` at boundary `10`.
2. `SignalBatch` sequence `1`, ingestion sequence `11`.
3. A closing `DeliveryGap` with `afterBatchSequence: "1"`.

Snapshot completion schedules a microtask and sets `#flushingSnapshot`. The valid batch enters `#pendingLive`. The gap then terminates the handle and clears that array before the microtask executes.

The consumer receives neither batch 1 nor an indication that the client discarded it. The gateway's gap explicitly identifies batch 1 as already delivered.

I reproduced the terminal state with `bufferedBatches === 0` and `droppedBatches === 0`.

**Minimal fix:** Serialize completion, accepted live batches and terminal events through one ordered delivery path. Preserve validated batches preceding an abnormal termination for iteration, and deliver callbacks in order before reporting the terminal error.

**Missing coverage:** `round6.test.ts` checks snapshot-before-live ordering, and `subscription.test.ts` checks gaps independently. Neither combines completion, valid batches and termination within the same event-loop turn.

### H2. Removing a callback can deliver older observations after newer ones

**`packages/client/src/subscription.ts:701–723,825–847`**

A reachable variation of the round-seven regression is:

1. Batch 1 arrives without a consumer.
2. Register a callback. Batch 1 moves into the deferred callback outbox.
3. Start an iterator and call `next()`.
4. Batch 2 arrives before the callback microtask runs. It immediately satisfies the iterator's pending read.
5. Remove the callback. Its undelivered batch 1 returns to the iterator queue.

The iterator observes **2, then 1**. A consumer applying observations in delivery order can roll current state backward.

I reproduced this ordering using `FakeHub`.

**Minimal fix:** Before satisfying an iterator read, account for older undelivered entries in the callback outbox. Maintain a single ordered backlog with separate consumption progress, or reserve older entries for the iterator before offering newer ones.

**Missing coverage:** `round7.test.ts` removes the callback before the second batch arrives. Add the second batch before removal.

### H3. A failed unsubscribe from a previous connection can tear down a successful reconnect

**`packages/client/src/client.ts:756–787,1007–1041`**

`#releaseOnServer` checks the `HubConnectionLike` object's identity and its current state. Automatic reconnect reuses that object.

1. Subscription A starts `Unsubscribe`.
2. The transport reconnects while its invocation remains outstanding.
3. Verification succeeds and subscription B starts, potentially reusing A's ID.
4. A's old invocation rejects or returns an invalid confirmation.
5. The hub object is again `Connected`, so the old release calls `#dropConnection` and stops it.

B becomes interrupted despite belonging to the new connection. I reproduced this with a delayed invocation using the supported hub factory.

**Minimal fix:** Assign an SDK connection epoch, advance it on interruption or detachment, and capture it with each handle. Recheck the epoch after asynchronous releases before applying failure recovery to the transport.

**Missing coverage:** Delayed unsubscribe rejection across successful reconnect and ID reuse. Existing reconnect tests cover superseded verification responses, but do not extend that ownership check to release operations.

### H4. Accepted invocation results bypass the required acknowledgement event

**`packages/client/src/client.ts:426–449,1080–1106`**  
**`packages/client/src/subscription.ts:48–55,374–399,440–455`**

An accepted invocation result without a `SubscriptionAck` event activates the handle and replays staged events. A missing acknowledgement can therefore yield a live handle, contrary to the binding event-driven acknowledgement decision in `.agents/context/architecture.md:89`.

There is a second failure in confirmation matching. If the event and invocation result have identical identity fields but different effective delivery or snapshot settings, `sameAcknowledgement` considers them equal. The consumer can receive an acknowledgement describing a different policy from the confirmed one.

**Minimal fix:** Require the accepted acknowledgement event before activating a subscription. Treat invocation acceptance as confirmation, compare effective policy as well as identity, and bound the wait for a missing event. Release an apparent acceptance if confirmation fails.

**Missing coverage:** `subscription.test.ts` explicitly accepts the missing-event fallback. Replace that expectation with the binding contract and add contradictory effective-policy tests.

### H5. Valid gateway numeric values can fault subscriptions or disable catalog validation

**`packages/client/src/validate.ts:173–175,331–332,526–539,577–582`**  
**`packages/client/src/types.ts:79–81`**

Three concrete interoperability failures exist between the TypeScript validators and the gateway:

| Input | Incorrect SDK outcome |
|---|---|
| `expectedRange.maximum: 1e19` | The lossless parser produces a `LosslessNumber`. `optionalNumber` rejects the otherwise finite catalog bound. |
| Float32 value `3.4028235e38` | The SDK rejects the double approximation even though conversion to Float32 produces a finite value accepted by the gateway. |
| Decimal string `"1.00000000000000000000000000000"` | The gateway admits the invariant decimal string unchanged. The SDK rejects its scale and faults an otherwise valid subscription. |

The corresponding gateway behavior is in `src/Moav.Application/Ingestion/SignalValueValidator.cs:30–32,73`. Catalog failure is especially consequential because lazy descriptor loading converts most catalog errors into structural-only observation validation.

**Minimal fix:** Accept finite lossless catalog bounds and expose their actual type. Check Float32 finiteness after `Math.fround`. Establish identical decimal precision and range rules across gateway and SDK, preserving the original string.

**Missing coverage:** Shared cross-language numeric boundary fixtures. `round4.test.ts` tests ordinary Float32 boundaries and explicitly encodes the stricter decimal policy without testing gateway interoperability.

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