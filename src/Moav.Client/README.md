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
