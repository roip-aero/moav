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

