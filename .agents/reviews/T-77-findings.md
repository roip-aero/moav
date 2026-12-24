### H4. C# request cleanup can block a completed or cancelled wait forever

**Files:** `src/Moav.Client/RequestWatch.cs:95,213–229`, `src/Moav.Client/RequestHandle.cs:144`

`ReleaseWatchAsync` retries indefinitely while the connection remains current. `DisposeAsync` waits for that worker, and `RequestHandle.WaitAsync` disposes its watch before returning.

If the gateway repeatedly rejects or fails `Unsubscribe` while the connection remains healthy, a caller that already retrieved the terminal result never receives it. Local cancellation and registration timeout can also become stuck in cleanup.

**Minimal fix:** Bound foreground cleanup using the configured request timeout. Retain ownership of outstanding release attempts in a tracked background task until confirmation or connection termination.

Violates T-57 and `docs/specification/sdk.md:14–16`.

### M7. TypeScript watch disposal can leak gateway registrations

**File:** `packages/client/src/request-watch.ts:192–214`

Disposal removes the watch from the client’s tracking set and caches one unregister promise. If `Unsubscribe` fails transiently before releasing the gateway registration, subsequent disposal calls return the same rejected promise. The SDK no longer tracks the registration.

Repeated failures consume the connection’s subscription quota until disconnect, even while `activeSubscriptionCount` reports zero.

**Minimal fix:** Track pending releases until acknowledged or the connection generation ends. Retry transient failures with bounded foreground waiting and tested background cleanup.

Violates T-58’s independent cleanup requirement.

### M8. TypeScript broad request watches retain completed identities indefinitely

**File:** `packages/client/src/request-watch.ts:19,121–136,201`

Every observed request ID is stored in `#seen`, including terminal requests. Entries are removed only when the watch is disposed.

A permanently connected dashboard watching all requests accumulates every completed identity for its entire lifetime, even after the ledger’s retention process deletes the corresponding records.

**Minimal fix:** Expire completed entries using a retention-aware policy or prune them after authoritative scans establish that the records are gone. Preserve revision protection for unresolved requests.

Violates the bounded-resource requirement in `docs/specification/verification.md:30`.

### M9. Asynchronous TypeScript watch callbacks can cause unhandled promise rejections

**File:** `packages/client/src/request-watch.ts:136`

The callback is invoked synchronously and its return value is discarded. TypeScript permits an asynchronous function where a callback returning `void` is expected.

If an application supplies an async callback that rejects after an `await`, the surrounding reconciliation error handler cannot observe that rejection. In Node environments configured to terminate on unhandled rejections, this can terminate the consumer process.

**Minimal fix:** Accept callbacks returning `void | Promise<void>` and observe their completion inside the reconciliation error boundary. Test both synchronous throws and asynchronous rejections.

### M10. C# accepts malformed terminal outcomes as authoritative results

**Files:** `src/Moav.Client/RequestClient.cs:89–96`, `src/Moav.Contracts/Requests/Requests.cs:82–96`

C# validates the terminal status and result presence but does not require the completion timestamp, uncertainty indicator or a structured failure error.

A response containing a valid request identity and revision with `"status":"failed","outcome":{}` can be returned as a completed failure with a default timestamp and `EffectUncertain == false`. The TypeScript client rejects the equivalent response.

**Minimal fix:** Require mandatory outcome properties during deserialization and enforce consistent status, error and result combinations in both SDKs. Add shared malformed-outcome fixtures.

Violates the envelope-validation requirement in `docs/specification/sdk.md:18`.

### L1. TypeScript and gateway disagree on filters containing empty collections

**Files:** `packages/client/src/request-watch.ts:115–119,138–144`, `src/Moav.Gateway/Hubs/SubscriptionDispatcher.Requests.cs:119–135`

The gateway ignores empty collections when choosing the active filter. TypeScript chooses a filter based on property presence.

A caller passing `{ requestIds: [], all: true }` can receive a successful all-request subscription acknowledgement, while the SDK performs an empty request-ID snapshot and discards every notification.

**Minimal fix:** Normalize filters before registration or reject ambiguous filter objects consistently on both sides. Use the normalized filter for snapshot and notification matching.

### L2. Lost-acknowledgement integration tests do not prove single provider execution

**Files:** `tests/Moav.Client.Tests/RequestTests.cs:42–43`, `packages/client/test/request-gateway.test.ts:68–71`

Both SDK tests establish a single durable identity and a single Running transition. Neither counts actual provider invocations.

A dispatcher regression that invokes a provider twice after one Running commit could still satisfy both assertions.

**Minimal fix:** Instrument the synthetic executor with a test-only invocation counter or durable invocation log and assert exactly one invocation per accepted identity after replay.

This leaves part of the T-57 and T-58 acceptance criteria unproven.

---

**M5 exit verdict: NOT READY.** The dispatcher has deadline and shutdown races, late evidence can be lost, SDK cleanup can hang or leak registrations, and the mandatory T-59 crash-recovery and parity gate remains outstanding. This was a read-only static review. No files were edited and no test suites were executed.
