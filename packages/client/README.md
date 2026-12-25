# @moav/client

TypeScript SDK for Moav discovery, current state, history, live subscriptions and durable operations. ES modules with type
declarations and source maps. It runs in browsers and Node.js 20 or later. The only runtime dependency is
`@microsoft/signalr`.

## Usage

```ts
import { CommunicationClient, MoavSubscriptionError, valuePresence } from '@moav/client';

const client = new CommunicationClient({ baseUrl: 'http://127.0.0.1:5080', applicationId: 'my-app' });
try {
  // Discover streams. Never hardcode identities.
  const catalog = await client.getCatalog();
  const signal = catalog.signals.find((s) => s.valueType === 'int32' || s.valueType === 'float64');
  const entity = catalog.entities.find((e) => e.providerId === signal?.providerId);
  if (!signal || !entity) throw new Error('no numeric stream');
  const stream = { providerId: signal.providerId, entityId: entity.id, signalId: signal.id };

  // REST is authoritative for current state.
  const current = await client.queryCurrentSignals([stream]);
  console.log(current.items[0]?.latest?.value);

  // Real-time delivery needs an explicit connect (checks API compatibility first).
  await client.connect();
  const subscription = await client.subscribeSignals({ streams: [stream], delivery: 'everyObservation' });
  console.log('snapshot', await subscription.snapshot);

  // Use callbacks...
  const off = subscription.onBatch((batch) => console.log(batch.batchSequence, batch.observations.length));
  // ...or async iteration (one iterator at a time).
  for await (const batch of subscription) {
    for (const observation of batch.observations) {
      // 'present' | 'null' (explicit JSON null) | 'absent' (no value key)
      console.log(valuePresence(observation), observation.value, observation.ingestionSequence);
    }
    break;
  }
  off();
  await subscription.unsubscribe();
} catch (error) {
  if (error instanceof MoavSubscriptionError) console.error(error.code, error.rejections);
  else throw error;
} finally {
  await client.dispose();
}
```

## Typed reads, resolution and cache

All REST calls work without `connect()`.

```ts
import { CommunicationClient, type TypedContract } from '@moav/client';

interface Reading {
  level: number;
}
const contract: TypedContract<Reading> = {
  schemaVersion: 1,
  validate: (value: unknown): value is Reading =>
    typeof value === 'object' && value !== null && typeof (value as Reading).level === 'number',
};

const client = new CommunicationClient({ baseUrl: 'http://127.0.0.1:5080', cache: { capacity: 500 } });
const [key] = await client.resolveReports({ search: 'overview' });
if (key) {
  const read = await client.readReport(key, contract);
  if (read.outcome === 'value') console.log(read.value.level);

  await client.connect();
  const handle = await client.subscribeTypedReports({ streams: [key] }, contract);
  handle.onBatch((batch) => console.log(batch.observations.map((o) => o.data.level)));
  console.log(client.cache?.getReport(key));
}
await client.dispose();
```

- **Discovery.** `getSignal`, `getReport` and `getEntity` read one descriptor. The paged methods accept `search`.
  `resolveSignals` and `resolveReports` turn a provider, entity, text, category prefix or tag selector into explicit
  stream keys. `getSchema` fetches a versioned schema on first use.
- **Typed outcomes.** `readReport` returns `value`, `unavailable` or `schemaMismatch`. `readSignal` also returns
  `null`, `absent` or `typeMismatch`. A payload that fails the schema or your validator throws `MoavValidationError`.
- **Typed subscriptions.** Streams are verified before subscribing and every payload before delivery. A violation
  faults the handle with `MoavValidationError`, so invalid data reaches no snapshot, callback or iterator.
- **Limits of typed signals.** A signal value is checked against its logical type and your validator, not against the
  report schema. When a report or signal (including its last valid sample) has an unverified catalog revision,
  typed reads return `schemaMismatch` and typed subscriptions fault. Present signals must have valid measurements.
- **Schema validation.** Draft 2020-12 without code generation; large and high-precision numbers are compared
  exactly. The validator checks dates, times, UUIDs, IPv4 addresses and numeric ranges. It rejects unsupported
  gateway assertions, external references and unsupported dialects.
- **Cache.** Off unless configured. It holds the latest eligible observation of subscribed streams, evicting the
  least recently updated one at capacity. `origin` is `live`, `restored` or `recovered`; `stale` is set while
  disconnected and until an outage's value is confirmed. Unsubscribing the last owner removes the stream. Values held
  at a disconnect stay, marked stale. Query and read methods never use the cache.

## Behaviour

- **Exact representations.** 64-bit integers (`ingestionSequence`, `generation`, `batchSequence`, …) stay decimal strings.
  Timestamps stay the gateway's ISO 8601 strings. Signal values are `unknown`. An explicit `"value": null` is different
  from a missing `value` key. Use `valuePresence`, `isExplicitNull`, `isAbsent` or `observationValue`, and the checked
  accessors `numberValue`, `stringValue` and `booleanValue`.
- **Lossless numbers.** REST bodies and hub frames are parsed by a built-in lossless JSON parser. The hub uses
  `LosslessJsonHubProtocol`, a subclass of SignalR's `JsonHubProtocol`. The rule, decided on the token's digits:
  - A token that is mathematically an integer (any spelling: `12`, `1.2e1`, `1e19`) is a plain `number` only when its
    magnitude is at most `Number.MAX_SAFE_INTEGER`; every such integer is exact as a double. Any larger integer is a
    `LosslessNumber`, e.g. `9007199254740992`, `9007199254740993`, `1000000000000000100` (whose nearest double is
    `1000000000000000128`, although it prints as the same text), `1e19` and `18446744073709551615`.
  - A non-integer token is a plain `number` only when its decimal value equals the shortest round-trip spelling of the
    nearest double, so writing the number back reproduces the value that was sent. All non-integers with at most 15
    significant digits pass; longer ones such as `123456789012345678.5` or `0.10000000000000000555` become
    `LosslessNumber`.
  - Tokens that overflow to infinity or underflow to zero are `LosslessNumber`.

  A `LosslessNumber` holds the exact source text in `.value` and offers `isInteger`, `toBigInt()` (exact, also for
  exponent forms) and `toNumber()`. Check for it with `isLosslessNumber(x)`.
  `numberValue()` returns `undefined` for a `LosslessNumber`. `JSON.stringify` writes a `LosslessNumber` as a string.

- **Validation.** Every M1 REST body and hub envelope is validated before you receive it: required fields and types,
  known enum strings, and agreement between `availability` and `value`. int64 fields must be canonical decimal strings
  (no leading zeros, no `-0`) within the signed range `-9223372036854775808`..`9223372036854775807`; the range is checked
  on the text, never via `Number`. Timestamps must match the gateway's `UtcTimestamp` shape
  (`YYYY-MM-DDTHH:MM:SS[.f]` with 1-7 fraction digits, then `Z` or `±HH:MM` up to `±14:00`) and be a real calendar date and
  time: month 01-12, a day that exists in that month (leap years included), hour 00-23, minute and second 00-59. They are
  returned as the original string, never as `Date`. `isInt64String` and `isWireTimestamp` expose these checks.
  A REST violation rejects with `MoavProtocolError`, which carries `path` and `context`. A malformed hub event for a
  subscription ends that handle as `faulted` with `MoavProtocolError` and releases it. The `validate*` functions are
  exported.
- **Value representations.** Present values are checked against their signal descriptor (contracts.md "Value
  semantics"), found by `providerId` + `signalId` in the most recently fetched catalog when the observation's
  `catalogRevision` matches it. Without a cached catalog, `queryCurrentSignals()` and `subscribeSignals()` fetch it once
  (lazily); a catalog revision reported at connect, reconnect or in a current-state answer that differs from the cached
  one triggers a fresh fetch. The rules:
  - `boolean`, `string`: the matching JSON primitive. `enum`: a string among the descriptor's `enumValues`.
  - `int32`, `uint32`: a plain JSON integer in range (a `LosslessNumber` is always out of range).
  - `float32`, `float64`: a finite JSON number (in the float32 range for `float32`); a `LosslessNumber` is allowed, since
    integral doubles such as `1E+300` arrive that way.
  - `int64`: a canonical signed decimal string in range. `uint64`: a canonical decimal string up to
    `18446744073709551615`. `decimal`: `-?(0|[1-9]\d*)(\.\d+)?` with no exponent or scale limit. The SDK preserves the
    original string, including negative zero and trailing zeros. All checked on the text (`isUint64String`,
    `isDecimalString`).
  - `timestamp`: a wire timestamp string. `array`: a JSON array. `object`: a JSON object.

  A mismatch rejects a REST call, or faults the subscription (and releases it), with `MoavProtocolError` whose path ends
  in `.value`. When no descriptor is available (catalog unavailable, another revision, or an unknown signal), the value
  is validated structurally only and counted in `client.unverifiedObservations` and the handle's
  `unverifiedObservations`. Only an incompatible catalog (`MoavCompatibilityError`) fails the call that needed it.

- **Nested identity.** Every observation delivered by a subscription must carry the acknowledged `gatewaySessionId` and
  belong to a requested stream (absent and null `entityId` are the same stream); every snapshot state must be a
  requested stream, and its `latest` and `lastValid` must carry the acknowledged session and the state's own stream. A
  violation is a protocol violation and is handled like every other one inside an acknowledged envelope: the
  subscription faults with `MoavProtocolError` (and is released), so foreign data is never delivered. (Restored state
  from an earlier gateway session is not part of M1; if it arrives later this rule will need to account for it.)
  `queryCurrentSignals()` applies the stream checks to its answer (every item a requested stream, its `latest` and
  `lastValid` belonging to it and carrying the response's `gatewaySessionId`) and rejects with `MoavProtocolError`.
- **Snapshot boundary.** A snapshot is captured at one ingestion boundary: the first `Snapshot` chunk fixes its
  `boundarySequence`, and every later chunk and the `SnapshotComplete` must carry the same one. A mismatch faults the
  subscription with `MoavProtocolError` (path `$.boundarySequence`), rejects `snapshot`, and releases the
  subscription.
- **Errors.** Failures throw typed errors and never return error values. `MoavApiError` carries `status`, `code`, `traceId`
  and `errors`, plus `rejections` for current queries. `MoavCompatibilityError` means the API major differs.
  `MoavSubscriptionError` carries `code` and per-stream `rejections`; a rejected subscription registers nothing.
  `MoavDeliveryGapError` (code `DELIVERY_GAP`) means the gateway lost observations and closed the subscription, so
  subscribe again. `MoavConnectionError` covers an unreachable gateway, timeouts and lost connections (`timedOut` marks a
  timeout). `MoavProtocolError` reports a contract violation by the gateway. `MoavDisposedError` is thrown after
  `dispose()`. Aborts reject with the signal's reason. Cancellation is decided by `signal.aborted`, so custom reasons and
  `AbortSignal.timeout()` behave the same.
- **AbortSignal.** Every async method accepts `{ signal }`. For `subscribeSignals`, aborting before the acknowledgement
  frees the caller's ID immediately. The SDK retains only a wire route for the cancelled attempt until the
  gateway answers or the connection ends. A late acceptance triggers one unsubscribe for that wire ID.
  Other subscriptions continue even if the answer never arrives. Aborting after acknowledgement unsubscribes the handle.
- **Retries.** GET requests and the current-state query make up to 3 total attempts. They retry on network errors,
  timeouts, 408, 429 and 5xx (except 501). The delay is exponential backoff with jitter, or `Retry-After` up to
  `retry.maxDelayMs`. No other 4xx is retried. `requestTimeoutMs` (default 30 s) applies to each attempt.
- **Catalog caching.** `getCatalog()` rejects with `MoavCompatibilityError`, and caches nothing, when the catalog's
  `apiVersion` major is not 1 (REST does not depend on `connect()`'s check). It revalidates with `If-None-Match`. A
  `304` returns the cached manifest. The
  `manifest` and `full` views are cached separately. Reconnect reuses completed signal descriptors only when
  both the adapter instance and catalog revision match.
- **Connection notifications.** Read `client.connectionState` for the initial value. Register a listener for
  subsequent changes with `const off = client.onConnectionStateChange(state => console.log(state))`.
  The callback receives a `ConnectionState` (`connecting`, `connected`, `reconnecting`, `disconnected` or `disposed`).
  The SDK queues distinct transitions in order as microtasks and isolates listener errors. Call `off()` to stop
  notifications, including queued ones. Disposal sends the final `disposed` event and clears listeners.
- **Connection.** `connect()` calls `/system/info`, checks that the API major is 1, then opens the SignalR hub
  `/hubs/v1/communication`. Once the transport is up it reads `/system/info` again and only then reports `connected`,
  so the gateway session it checks envelopes against belongs to the gateway the transport actually reached. A transport
  that drops or reconnects during that read is discarded and the try is repeated.
  - Transient failures (network errors, timeouts, 408/429/5xx from `/system/info`, a failed transport start) are retried
    immediately, then after about 1, 2, 5, 10 and 30 s and then every 30 s. Jitter is ±20 % but never pushes a delay
    above 30 s. Like sdk.md's "until stopped", there is no default deadline: retries continue until `connect()`
    succeeds, `disconnect()`/`dispose()` stops it, or the gateway answers something permanent (an incompatible API
    major, another 4xx, a malformed body). `connectTimeoutMs` is an optional caller deadline: when the next retry would
    start at or after it, `connect()` rejects with the last failure (`0` tries once). Aborting the `signal` of one
    `connect()` call only stops that caller from waiting.
  - Concurrent calls share one attempt, and calling it again while connected does nothing. While an existing
    connection is reconnecting, `connect()` callers share one wait that resolves when it is verified again and rejects
    if it is stopped.
  - `disconnect()` and `dispose()` also stop an attempt that is still starting, including its pending transport, and
    wait for it to settle. The next `connect()` starts a fresh attempt.
  - `disconnect()` closes every handle, and the client can connect again.
  - `dispose()` is idempotent: it aborts REST calls and connection attempts, stops the hub and closes every handle.
    Concurrent calls share cleanup. Successful disposal is permanent.
  - `disconnect()` and `dispose()` resolve only after every transport stop has settled, including stops started by a
    concurrent `disconnect()`, by a connection attempt, or by an unconfirmed `Unsubscribe`; concurrent callers share
    each stop. If `stop()` fails while the transport still reports itself connected, they reject with
    `MoavConnectionError`, and the next `disconnect()`/`dispose()` tries that transport again.
  - After a drop, the hub reconnects automatically on the same schedule (`JitteredRetryPolicy`, never giving up) until
    `disconnect()`/`dispose()`. After the transport reconnects, the client stays `reconnecting` until `/system/info`
    confirms compatibility and refreshes the gateway session; no subscription can be made in between. Transient
    failures of that check are retried on the same schedule. An incompatible API major (or another permanent answer)
    stops the connection for good. An answer that belongs to an earlier reconnect is ignored.
- **Subscription ordering.** The client registers routing under the subscription ID before it invokes `SubscribeSignals`.
  The gateway sends `SubscriptionAck`, then `Snapshot`/`SnapshotComplete`, then `SignalBatch`. Events that arrive before
  any acknowledgement (`Snapshot`, `SnapshotComplete`, `DeliveryGap` and batches) are held, not acted on: their
  generation and revision can only be checked against the acknowledgement. On acknowledgement the matching ones are
  replayed in arrival order and the rest are dropped and counted in `staleEnvelopes`, so a stale `SnapshotComplete`
  cannot resolve the snapshot and a stale closing `DeliveryGap` cannot end the handle or suppress its release. If the
  request is rejected, held events are discarded.
- **Buffering.** Each handle has a bounded buffer of batches: `bufferCapacity`, default 1024, also settable per client
  with `subscriptionBufferCapacity`. It fills while an async iterator is active or while no consumer is attached yet. The
  first `onBatch` callback receives that backlog. Callbacks alone never fill it. When the buffer is full,
  `overflowPolicy: 'dropOldest'` (the default) discards the oldest batch and counts it in `droppedBatches`.
  `overflowPolicy: 'fault'` ends the handle as `faulted` with `BUFFER_OVERFLOW` and releases the gateway subscription.
  `discontinuities` counts `batchSequence` gaps. Before the acknowledgement, batches (and snapshot and gap events) go to a
  separate staging buffer, not the delivery buffer. On acknowledgement only the batches that match its generation and
  revision enter the delivery buffer, and the overflow policy applies to them alone; stale staged batches are dropped,
  counted in `staleEnvelopes`, and never count against `bufferCapacity`. The staging buffer is bounded at
  `bufferCapacity + 1024` events (`STAGING_SLACK`); past that the handle faults with `BUFFER_OVERFLOW` (the gateway
  acknowledges before it sends data, so only a misbehaving gateway reaches it).
- **Callback order.** Batches reach callbacks strictly in arrival order. A backlog handed to the first callback is
  delivered before any later live batch, and a re-entrant delivery is queued behind the current one. Whether a batch is
  buffered for iteration is decided before callbacks run, so a callback that removes itself never causes a replay.
  Callbacks and iterators keep separate progress: when a new first callback takes over a backlog left by an iterator,
  it receives only batches newer than the last one callbacks already received, so no batch reaches callbacks twice or
  out of order. Each async iterator is tracked on its own: after `return()` (or completion) it stays inert, so its
  `next()` returns `done` without consuming the buffer and a repeated `return()` never settles another iterator's
  pending read. An abnormal end (`faulted`, `interrupted`) is thrown once to every iterator that reads after it.
- **Subscription identity.** Each attempt uses a fresh wire UUID. Subscription logs include both
  `subscriptionId` and `wireId`. The SDK maps it back to the caller's
  `subscriptionId` in acknowledgements, batches and gaps. The gateway sends an accepted `SubscriptionAck` event
  before completing the invocation. The result must confirm its identity and effective policy, otherwise the call
  rejects with `MoavProtocolError` and any acceptance it implies is released. Once acknowledged, every `Snapshot`,
  `SnapshotComplete`, `SignalBatch` and `DeliveryGap` must carry the acknowledged `gatewaySessionId`, `generation` and
  `revision`. Envelopes that do not match (stale or foreign) are dropped and counted in the handle's `staleEnvelopes`;
  they never end the handle, so an obsolete `DeliveryGap` cannot close a newer subscription. Batches buffered before the
  acknowledgement that turn out not to match it are dropped the same way.
- **Release exactly once.** Every subscription the gateway accepted is released exactly once, and never one the gateway
  closed itself. Acceptance is known from the invocation result or from an accepted `SubscriptionAck` event, whichever
  comes first, so a failed or malformed result after an accepted event is still released. An accepted `SubscriptionAck`
  that arrives after the call was cancelled (or the handle ended) starts the release at once, without waiting for an
  invocation result that may never come. This holds for an abort before the result (including an abort that lands right
  after it), an overflow before or after the acknowledgement, a protocol fault, `unsubscribe`/`dispose` (including from
  inside `onError`), and disconnect. When an automatic release (after an overflow or protocol fault) fails,
  `unsubscribe()`/`dispose()` on that handle reject with the same error.
- **Unsubscribe confirmation.** A handle keeps its routing until the gateway confirms the removal: `Unsubscribe`
  returned `true` or `false` (already gone), or the connection that owned it is gone (the gateway drops
  connection-scoped subscriptions with it). If the `Unsubscribe` invocation fails, or returns something other than a
  boolean, while the connection is healthy, removal cannot be confirmed. The client then stops the real-time connection,
  which makes the gateway release everything it held for it; other handles end as `interrupted`, and
  `unsubscribe()`/`dispose()` reject with `MoavConnectionError`. Call `connect()` again to resubscribe. Repeated calls on
  the same handle return the same settled outcome; there is no per-handle retry because the stop already guarantees the
  release.
- **Handle states.** A handle moves through `pending`, `initializing` and `live`, then ends in one of:
  - `closed`: after `unsubscribe`, `dispose` or `disconnect`. Iteration then completes normally.
  - `faulted`: after a delivery gap or an overflow under the `fault` policy. Iteration throws, `onError` callbacks run,
    and `closed` resolves with the error.
  - `interrupted`: after the connection drops. Iteration throws in the same way.

## Operations and requests

Use `getOperations({ providerId, search, limit, cursor })` for discovery and `getOperation(id, { providerId })`
for a descriptor. Resolve its schema references through `getCatalog({ view: 'full' })`. Supply a stable
`idempotencyKey` for each logical submission. The REST transport retries transient failures with the same
serialized body. If the response is lost, resubmit the original content with that key to recover the identity.
Use `LosslessNumber` for exact JSON numbers outside JavaScript's precision. Admission failures throw
`MoavApiError` with HTTP status, code and problem details.

Given a configured client and a `SubmitRequest` named `submission`, use `await client.execute(submission, { signal })`
for a terminal outcome, or keep the accepted identity with `submit`.

```ts
const handle = await client.submit(submission);
try {
  console.log(handle.requestId, handle.accepted.replayed);
  const detail = await handle.wait({ signal });
  if (detail.status === 'succeeded') {
    const result: unknown = detail.outcome.result; // Includes explicitly declared null.
    console.log(result);
  } else {
    console.log(detail.status, detail.outcome.error, detail.outcome.effectUncertain);
  }
} finally {
  handle.dispose();
}
```

Both wait paths poll authoritative REST detail every 500 ms and work without a hub connection.
The other terminal statuses are `failed`, `cancelled`, `timedOut` and `indeterminate`. Aborting a wait,
disposing a handle or disconnecting leaves accepted work intact. Only `handle.cancel()` or
`client.cancelRequest(requestId)` asks the gateway to cancel. Running work can finish after cancellation
is requested. Use `getRequest(requestId)` to resume inspection, `listRequests({ correlationId })` to find
requests and `getRequestEvents(requestId, { cursor })` to page through committed events.

After `await client.connect()`, call `await client.watchRequests({ requestIds: [requestId] }, onDetail)`.
Choose one filter per watch, including `{ correlationIds: [correlationId] }` or `{ all: true }`.
Each watch reads matching retained requests on registration and after automatic reconnect. Broad filters
can require many REST reads. Notifications trigger fresh detail reads and callbacks receive increasing
revisions, which can skip intermediate progress. Use event history for those transitions. Inspect
`watch.state` and `watch.error` for failures. Use `await watch.dispose()` to release just that registration.

## Health, provider and diagnostics

`getSystemHealth()`, `getProviderStatus()` and `getSystemDiagnostics()` read `GET /api/v1/system/health`, `/provider`
and `/diagnostics`. They work without a hub connection and validate the response at runtime. Unknown fields and
components are kept on the returned object. Counters are decimal strings.

```ts
await client.connect();
const handle = await client.subscribeHealth((health) => {
  console.log(
    health.status,
    health.sources.map((source) => `${source.providerId}: ${source.connectivity}`),
  );
});
// Later:
await handle.unsubscribe(); // or handle.dispose()
```

- The callback gets the complete health, first the current state and then each change. Changes in components this SDK
  version does not know are not reported on their own.
- Calls for one handle never overlap. While one runs, only the newest state waits, so a slow consumer skips
  intermediate states. A callback that throws or rejects is logged and the handle stays `live`.
- After an automatic reconnect each handle registers again and reconciles through REST. An unchanged state is not
  repeated.
- `handle.state` is `live`, `interrupted`, `recovering`, `closed` or `faulted`, and `handle.closed` resolves when it
  ends. `disconnect` and `dispose` close handles. A connection that closes by itself faults them.
- Aborting the `signal` passed to `subscribeHealth` rejects the pending call or ends the subscription.

## Known limits

- Explicit disconnect closes request watches. Register new watches after connecting again.
- Node 20 is the declared floor but is not yet exercised in CI. Development and tests use Node 24.

## Development

```sh
npm run build --workspace packages/client   # tsc -p tsconfig.build.json → dist/
npm test --workspace packages/client        # type-check + vitest (unit + integration)
```

The integration suite (`test/integration.test.ts`) builds and starts the real gateway with
`dotnet run --project src/Moav.Gateway/Moav.Gateway.csproj -c Release --no-launch-profile` on an ephemeral loopback port.
It uses synthetic provider A and kills the process tree afterwards. It needs the .NET SDK. Set `MOAV_SKIP_INTEGRATION=1`
to skip it.
