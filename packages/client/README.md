# @moav/client

TypeScript SDK for the Moav gateway: discovery, current state and live signal subscriptions. ES modules with type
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

## Behaviour

- **Exact representations.** 64-bit integers (`ingestionSequence`, `generation`, `batchSequence`, …) stay decimal strings.
  Timestamps stay the gateway's ISO 8601 strings. Signal values are `unknown`. An explicit `"value": null` is different
  from a missing `value` key. Use `valuePresence`, `isExplicitNull`, `isAbsent` or `observationValue`, and the checked
  accessors `numberValue`, `stringValue` and `booleanValue`.
- **Errors.** Failures throw typed errors and never return error values. `MoavApiError` carries `status`, `code`, `traceId`
  and `errors`, plus `rejections` for current queries. `MoavCompatibilityError` means the API major differs.
  `MoavSubscriptionError` carries `code` and per-stream `rejections`; a rejected subscription registers nothing.
  `MoavDeliveryGapError` (code `DELIVERY_GAP`) means the gateway lost observations and closed the subscription, so
  subscribe again. `MoavConnectionError` covers an unreachable gateway, timeouts and lost connections (`timedOut` marks a
  timeout). `MoavDisposedError` is thrown after `dispose()`. Aborts reject with the signal's reason.
- **AbortSignal.** Every async method accepts `{ signal }`. For `subscribeSignals`, aborting before the acknowledgement
  cancels the call and releases a late acceptance. Aborting after the acknowledgement unsubscribes the handle.
- **Retries.** GET requests and the current-state query make up to 3 total attempts. They retry on network errors,
  timeouts, 408, 429 and 5xx (except 501). The delay is exponential backoff with jitter, or `Retry-After` up to
  `retry.maxDelayMs`. No other 4xx is retried. `requestTimeoutMs` (default 30 s) applies to each attempt.
- **Catalog caching.** `getCatalog()` revalidates with `If-None-Match`. A `304` returns the cached manifest. The
  `manifest` and `full` views are cached separately.
- **Connection.** `connect()` calls `/system/info`, checks that the API major is 1, then opens the SignalR hub
  `/hubs/v1/communication`. Concurrent calls share one attempt, and calling it again while connected does nothing.
  `disconnect()` closes every handle and the client can connect again. `dispose()` is idempotent: it aborts REST calls,
  stops the hub and closes every handle. The hub reconnects automatically after 0, 1, 2, 5, 10 and 30 s.
- **Subscription ordering.** The client registers routing under the subscription ID before it invokes `SubscribeSignals`.
  The gateway sends `SubscriptionAck`, then `Snapshot`/`SnapshotComplete`, then `SignalBatch`. Batches that arrive before
  any acknowledgement are buffered. If the request is rejected, they are discarded.
- **Buffering.** Each handle has a bounded buffer of batches: `bufferCapacity`, default 1024, also settable per client
  with `subscriptionBufferCapacity`. It fills while an async iterator is active or while no consumer is attached yet. The
  first `onBatch` callback receives that backlog. Callbacks alone never fill it. When the buffer is full,
  `overflowPolicy: 'dropOldest'` (the default) discards the oldest batch and counts it in `droppedBatches`.
  `overflowPolicy: 'fault'` ends the handle as `faulted` with `BUFFER_OVERFLOW` and releases the gateway subscription.
  `discontinuities` counts `batchSequence` gaps.
- **Handle states.** A handle moves through `pending`, `initializing` and `live`, then ends in one of:
  - `closed`: after `unsubscribe`, `dispose` or `disconnect`. Iteration then completes normally.
  - `faulted`: after a delivery gap or an overflow under the `fault` policy. Iteration throws, `onError` callbacks run,
    and `closed` resolves with the error.
  - `interrupted`: after the connection drops. Iteration throws in the same way.

## Known limits (M1)

- Subscriptions are not recovered after a reconnect. When the hub starts reconnecting, every handle becomes `interrupted`
  and you must subscribe again. The `recovering` state is reserved.
- Signal subscriptions only. Reports, history, operations and health subscriptions come in later milestones.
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
