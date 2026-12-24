# Moav.Provider.Testing

Conformance checks for Moav provider adapters. The library depends only on `Moav.Provider.Abstractions`,
`Moav.Contracts` and the .NET runtime, so it works with any test framework. Feed it synthetic data only.

```csharp
var result = await ProviderConformance.CheckAsync(() =>
{
    var clock = new FakeTimeProvider();
    var provider = new MyProvider(clock); // Your adapter, one fresh instance per call.
    return new ProviderUnderTest(provider, provider, provider, provider)
    {
        Advance = _ => { clock.Advance(TimeSpan.FromSeconds(1)); return Task.CompletedTask; },
        ReportsPerTick = 1,
    };
});

result.EnsurePassed();
```

`CheckAsync` covers the catalog, reports, stop before start, cancellation and shutdown. Each check is also public on
its own, as are `CatalogConformance.Check` and `ReportConformance.Check`. Findings are `ConformanceDiagnostic` values
with stable codes such as `report.value.type` or `cancellation.read.ignored`, without times or session IDs.

What the lifecycle checks require:

- An initialized, not yet started provider yields nothing and keeps readers waiting.
- A cancelled read throws `OperationCanceledException`. `StartAsync` with a cancelled token throws it too.
- `StartAsync` and `StopAsync` are idempotent, and the provider can start again after stopping.
- `StopAsync` and `ReleaseAsync` complete pending reads. Stopped sources report `Stopped` and `Unavailable`.
- `HealthChanged` delivers the same sources as `Current`.

## Limits

- Catalog checks are structural. JSON Schemas are not compiled and signal paths are not checked against them. The
  gateway does both before readiness. To validate report data against its schema, set
  `ProviderConformanceOptions.SchemaValidator` to your JSON Schema validator.
- Operations are checked only for identifiers, origins and schema references. Execution is not exercised.
- Timeouts bound asynchronous waits. A provider method that blocks its calling thread also blocks the check.
