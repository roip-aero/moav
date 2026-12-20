# Application operation lifecycle

Discover approved operations from the catalog. Descriptors include providerId, stable ID, version, description, category, input and output schemas, semantic capabilities, target policy (none, optional or required), allowed entity types, timeout bounds, progress, cancellation and concurrency. No UI definitions. Local simulator controls and deliberately failing test handlers are allowlisted. No dynamic dispatch to scripts, destinations or raw messages.

```json
{
  "providerId":"demo.uav-a",
  "operationId":"a.generate-sample",
  "operationVersion":1,
  "entityId":"unit-a",
  "correlationId":"investigation-123",
  "idempotencyKey":"11111111-2222-4333-8444-555555555555",
  "input":{"count":5}
}
```

## Admission and idempotency

Validate the envelope and required key. Resolve existing keys before checking new-work capacity. Compare canonical fingerprints of adapter, origin, operation, version, target, input and execution options. Concurrent equivalent submissions resolve to one durable request. Return its existing identity and status. Different content under the same key yields 409. Keep keys at least 24 hours and through the nonterminal lifetime.

For new work validate registry, target, schema, availability and limits. Commit the unique key, accepted state, deadline, immutable execution context, schema references and first lifecycle event to requests.db before HTTP 202 with Location and requestId. Dispatch only committed work. Never infer completion from acceptance. An immediate terminal event may precede the client's acknowledgement. Reconcile by revision and REST.

| Failure before acceptance | Status |
| --- | --- |
| Malformed envelope or missing key | 400 |
| Unknown operation | 404 |
| Version or key conflict | 409 |
| Schema or target invalid | 422 |
| Capacity exhausted | 429 |
| Required provider or ledger unavailable | 503 |

Reject with structured errors and bounded diagnostics without an accepted record. Record application and client IDs for filtering only.

## Transitions

| Current | Allowed next |
| --- | --- |
| Accepted | Running, Cancelled, TimedOut, Failed |
| Running | Succeeded, Failed, TimedOut, CancellationRequested, Indeterminate |
| CancellationRequested | Cancelled, Succeeded, Failed, TimedOut, Indeterminate |
| All other states | Terminal and immutable |

Persist Running before dispatch. It means execution may have begun. Never automatically retry provider execution. On restart resume only demonstrably undispatched, compatible, unexpired Accepted work. Expire overdue queued work and fail incompatible work explicitly. Recover Running and CancellationRequested as Indeterminate when outcome cannot be established.

Use four workers, 100 pending, one execution per operation by default, optional shared concurrency groups and fair FIFO within each group. Enforce a total deadline from acceptance, normally 30 seconds and at most 120 seconds. Never dispatch expired work. Request cooperative cancellation on timeout. Bound outstanding work even if a handler ignores cancellation. Retain its concurrency slot until it exits. Record late evidence separately. Timeout makes no claim that work stopped.

Cancel queued work immediately. A running cancellable request enters CancellationRequested until confirmed. Noncancellable work returns conflict. Repeated cancellation returns current state. Aborting an SDK wait or closing a tab leaves accepted work intact. Serialize competing transitions by revision. Validate successful output including explicitly declared null. Invalid output becomes Failed with PROVIDER_OUTPUT_INVALID and uncertain underlying effect.

Persist authoritative transitions before lightweight notifications. Include requestId, operationId, correlationId, revision, timestamp, status and hasResult. Support optional percentage, stage and message. Throttle progress to four updates per second, persisting latest progress and lifecycle events. Retrieve authoritative result through REST. Query by application, client, correlation, time, operation or state. Keep terminal records, inputs, results and events 24 hours by default independently of observation retention. Never purge unresolved work.
