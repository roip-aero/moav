APPROVED

### Summary of Review
Task T-71 successfully implements the reference-counted BFF subscription manager (`SharedSubscriptionManager`, `SharedSubscription`, `SharedUpstream`, `SharingKey`, etc.) in `Moav.Examples.Bff` adhering strictly to ADR-011, `docs/specification/sdk.md §Reference consumers`, and `docs/specification/api.md §Recovery`.

#### Key Strengths:
- **Strict Adherence to Public Contracts:** Built entirely outside `Moav.Client` using public SDK interfaces (`ICommunicationClient`, `ISignalSubscription`, `IReportSubscription`).
- **Comprehensive Sharing Key:** Canonicalizes stream selections (independent of order) and incorporates all required dimensions (stream kind, provider, entity, delivery mode, interval, quality, snapshot, recovery mode, duration, buffer capacity, checkpoint).
- **Robust Concurrency & Lifecycle Management:** Uses `Lock`, thread-safe dictionary structures, bounded channels with proper backpressure / overflow handling (`SharedSubscriptionOverflowException`), and reference counting that correctly releases upstream subscriptions upon the last lease release or overflow.
- **Thorough Test Coverage:** Controlled fake SDK infrastructure and comprehensive unit/concurrency tests covering equivalent acquisition sharing, dimension differentiation, failure isolation, recovery/resumption, blocked consumer closure, cancellation, simultaneous release/reacquisition, and clean shutdown.

#### Project Registration Notes (for Orchestrator):
Do not edit `Moav.slnx` or `Directory.Packages.props` directly. The orchestrator should register:
1. `examples/Moav.Examples.Bff/Moav.Examples.Bff.csproj`
2. `tests/Moav.Examples.Bff.Tests/Moav.Examples.Bff.Tests.csproj`
into `Moav.slnx` and add any necessary project-to-project package references in `Directory.Packages.props` if required.
