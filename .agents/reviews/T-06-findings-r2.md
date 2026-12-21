- **Precision-sensitive values violate the wire contract.** `src/Moav.Application/Ingestion/SignalValueValidator.cs`, `src/Moav.Application/Ingestion/IngestionProcessor.cs`, and `src/Moav.Application/Catalog/SchemaPathChecker.cs` accept numeric `Int64` and `UInt64` values and forward them unchanged. Decimal strings pass catalog validation but fail ingestion. `contracts.md` requires invariant decimal strings for all three types. Align catalog validation, exact range and precision checks, and extracted wire values. Add serialization tests covering `UInt64.MaxValue` and exact decimals.

- **Integer validation can silently accept fractional values.** `src/Moav.Application/Ingestion/SignalValueValidator.cs` converts to `decimal` before checking integrality. Precision loss can turn a fractional number such as `1.00000000000000000000000000001` into an integer. Validate the original numeric representation without rounding and add regression tests proving atomic rejection.

- **Impossible array paths pass catalog validation.** `src/Moav.Application/Catalog/SchemaPathChecker.cs` ignores `maxItems`. A signal pointing to `/items/2` can pass readiness when the array permits at most two elements. Check declared array cardinality and forbidden preceding `prefixItems` before accepting an index. Add negative tests for both value and timestamp paths.

- **Schema complexity is insufficiently bounded.** `src/Moav.Application/Catalog/ReportSchema.cs` limits document nesting, while `src/Moav.Application/Catalog/SchemaPathChecker.cs` accepts unresolved paths after exceeding `MaxSteps`. Repeated local references combined with `allOf` can cause exponential traversal despite shallow document nesting. Enforce a total traversal budget, detect reference cycles, and reject catalogs exceeding supported complexity before readiness.

- **`OnChange` compares JSON formatting instead of logical values.** `src/Moav.Application/Live/SubscriptionQueue.cs` uses `GetRawText()` equality, so equivalent values such as `3` and `3.0`, or objects with different property ordering, generate spurious transitions. Use semantic JSON equality and add regression tests covering equivalent numeric and structured values.

- **Parallel metric tests can interfere with each other.** `tests/Moav.Application.Tests/MetricsTests.cs` and `tests/Moav.Application.Tests/StateAndAdmissionTests.cs` subscribe to every meter named `Moav.Ingestion`. Concurrent xUnit classes can mutate each other's unsynchronized measurement collections and produce intermittent failures. Filter listeners by meter instance or place both test classes in the same nonparallel collection.

## Notes (non-blocking)

- The deterministic snapshot barrier, subscription cleanup, admission-time receipt stamping, bounded channel, independent state, and freshness handling satisfy the corresponding acceptance criteria on inspection.
- Domain and Application introduce no ASP.NET or SignalR references.
- Review was read-only. No files were edited, and builds and tests were not executed.