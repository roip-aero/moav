# Request fixtures

Invented synthetic data shared by the gateway and both SDKs (requests.md, api.md).

| File | Contents |
| --- | --- |
| `operations-catalog.json` | The opt-in synthetic operation catalog. Select it with `Provider:CatalogPath`. The default catalog declares no operation. |
| `wire.json` | Exact wire names, status values, responses, errors, subscription filters and `RequestChanged` envelopes. |
| `fingerprints.json` | Equivalent and conflicting resubmissions of `base`. Submissions are strings so number text survives. |

## Wire rules

- `revision`, `generation` and `batchSequence` are decimal strings. A request starts at revision `"1"`. Every committed
  state or progress change adds one.
- A new submission and an equivalent resubmission both receive `202`, a `Location` header and the same identity.
  `replayed` tells them apart, and `status` is the current status, which may already be terminal.
- `outcome` is present only on a terminal request. `outcome.result` is present only on success. `"result": null` is a
  result; a missing `result` is not.
- `POST /requests/{requestId}/cancel` has no body and returns the request detail.
- Notifications and events never carry input or result bodies.

## Canonical fingerprint

The fingerprint covers the adapter instance ID, `providerId`, `operationId`, `operationVersion`, `entityId`, `input`
and `timeoutMs` as supplied (omitted differs from an explicit default). It excludes `idempotencyKey`, `correlationId`,
`applicationId` and `clientId`.

- Object members compare regardless of order. Duplicate member names make the envelope malformed.
- Array order is significant.
- Strings compare by their unescaped characters.
- Numbers compare by exact mathematical value (`5`, `5.0` and `50e-1` are equal). They are never rounded through a
  binary floating-point type.
- A missing member, an explicit `null`, a number and a string are all different.

## Competing transitions

Writes are serialized by revision: the first committed one wins and the loser reads the new state before deciding again.

- A terminal state never changes. Later handler results are recorded as late evidence.
- Queued cancellation and dispatch race for revision 1. If cancellation wins, the provider is not called.
- While `cancellationRequested`, whichever of cancelled, succeeded, failed or timedOut commits first wins. A success
  that commits keeps its result.
- A result observed at or after the deadline does not beat the deadline: the request becomes `timedOut` and the result
  is late evidence.
