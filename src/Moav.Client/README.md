# Moav.Client

C# SDK for the Moav gateway API v1: discovery, current state, history, live subscriptions and durable operations. It
depends on `Moav.Contracts` and client-side `Microsoft.*` libraries only, never on gateway, storage or hosting code.

```csharp
using Moav.Client;

await using var client = new CommunicationClient(new CommunicationClientOptions
{
    BaseAddress = new Uri("http://127.0.0.1:5080"),
    ApplicationId = "my-app",
});

var catalog = await client.GetCatalogAsync(cancellationToken: cancellationToken); // REST needs no connection.
await client.ConnectAsync(cancellationToken); // Real-time delivery does.
```

Discover sources, entities and signals from the catalog instead of hardcoding identities. With dependency injection,
register the client through `AddMoavClient`. One client is thread-safe and can be shared, for example by a BFF. Dispose
it with `await using` to release subscriptions and connections.

## Typed reads and subscriptions

Current-state reads go to the gateway over REST and need no connection. A contract names the logical type and the schema
version your code was written for. The SDK checks both against the catalog before it gives you a value.

```csharp
var schema = new SchemaReference("example.reading", 1);
var search = new CatalogSearch { Tags = ["sample"], ValueType = LogicalValueType.Int64 };
var stream = (await client.ResolveSignalStreamsAsync(search, cancellationToken))[0];
var contract = new SignalContract<long>(SignalTypes.Int64, schema);

var reading = await client.ReadSignalAsync(stream, contract, cancellationToken);
if (reading.Outcome == TypedReadOutcome.Value)
{
    Console.WriteLine(reading.Value); // Also: Null, Absent, Unavailable, TypeMismatch, SchemaMismatch.
}

await client.ConnectAsync(cancellationToken);
await using var subscription = await client.SubscribeSignalAsync(stream, contract, cancellationToken: cancellationToken);
await foreach (var batch in subscription.ReadAllAsync(cancellationToken))
{
    foreach (var item in batch.Where(item => item.Outcome == TypedReadOutcome.Value))
    {
        Console.WriteLine(item.Value);
    }
}
```

`ReadReportAsync` and `SubscribeReportAsync` take a `ReportContract<T>` and validate the whole payload against the
report's schema before deserializing it. A typed subscription that receives an invalid payload disposes itself and throws.
Raw reads and subscriptions check types but not the report schema; call `ValidateReportAsync` for that.

Schema validation covers the gateway's JSON Schema 2020-12 keyword set. An unknown keyword, dialect or non-local reference
throws instead of passing.

`format` is checked as the gateway checks it. The SDK supports `date-time`, `date`, `time`, `uuid`, `ipv4`, `decimal`,
`byte`, `sbyte` and `int16` through `uint128`. It throws `MoavCompatibilityException` for the other formats the gateway
enforces: `duration`, `email`, `idn-email`, `hostname`, `idn-hostname`, `ipv6`, `uri`, `uri-reference`, `iri`,
`iri-reference`, `uri-template`, `json-pointer`, `relative-json-pointer`, `regex` and `half`. Raw reads still work for
those reports. It also throws for a `date-time` with a leap second. Other format names are ignored.

## Signal cache

A cache is optional, belongs to one client and has a fixed capacity. It holds only streams you subscribe through it and
evicts the least recently used entry.

```csharp
await using var cache = client.CreateSignalCache(capacity: 100);
await using var lease = await cache.SubscribeAsync([stream], cancellationToken: cancellationToken);
if (cache.TryGet(stream, out var cached) && !cached!.Stale)
{
    Console.WriteLine($"{cached.Latest.Value} ({cached.Origin})");
}
```

A cached value is never used to answer a REST read. It is marked stale while no live subscription maintains it.

## Health, provider and diagnostics

`GetSystemHealthAsync`, `GetProviderStatusAsync` and `GetSystemDiagnosticsAsync` read
`GET /api/v1/system/health`, `/provider` and `/diagnostics` without a hub connection. Unknown fields and components are
ignored. A body that lacks a required field throws `MoavConnectionException`.

```csharp
await client.ConnectAsync(cancellationToken);
await using var health = await client.SubscribeHealthAsync((state, _) =>
{
    Console.WriteLine(state.Status);
    return Task.CompletedTask;
}, cancellationToken);
```

- The callback gets the complete health, first the current state and then each change.
- Calls for one handle never overlap. While one runs, only the newest state waits, so a slow consumer skips
  intermediate states. A callback that throws is logged and the handle stays live.
- After an automatic reconnect each handle registers again and reconciles through REST. An unchanged state is not
  repeated.
- `DisposeAsync` or `UnsubscribeAsync` releases one handle without waiting for a running callback. `Completion` ends
  when the handle does. `DisconnectAsync` and client disposal close handles. A connection that closes by itself faults
  them.
- The cancellation token of `SubscribeHealthAsync` only cancels that call.

## Failures

| Exception | Meaning |
| --- | --- |
| `MoavValidationException` | A payload contradicts its declared type or schema. |
| `MoavCompatibilityException` | The API version, catalog or schema does not fit this client or your contract. |
| `MoavResourceException` | A client-side resource bound was exceeded. |
| `MoavConnectionException` | The gateway could not be reached or answered with an invalid envelope. |
| `MoavSubscriptionException` | A live subscription failed. |

These are separate from operation outcomes: a failed request is reported by its handle's result, not by these types.
