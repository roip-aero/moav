APPROVED

### Summary of Changes & Architecture Alignment

- **Contracts & Fixtures (`src/Moav.Contracts/Subscriptions/ReportSubscriptions.cs`, `contracts/fixtures/delivery/v1.json`)**: Added immutable report subscription request/acknowledgement contracts, snapshot chunks, report batches, and update request types (including `UpdateSignalSubscription` and `UpdateReportSubscription`) with JSON round-trip fixtures. Preserved existing signal wire names and decimal-string sequences.
- **Live State & Routing (`src/Moav.Application/Live/LiveState.cs`, `LiveSubscription.cs`, `SubscriptionQueue.cs`)**:
  - Extended `LiveState` with `reportInterest` dictionary routing explicit `ReportKey` streams independently of signal streams.
  - Implemented atomic subscription replacement (`UpdateSignalSubscription`, `UpdateReportSubscription`), validating new stream lists fully before modifying registrations, preserving prior revision/queue state on failure, incrementing revision once on success, sealing previous queues, and inheriting comparison baselines.
  - Generalized `SubscriptionQueue<TKey, TObservation>` to handle both signal and report streams across all delivery modes (`EveryObservation`, `OnChange`, `Latest`) and quality policies.
- **Testing (`tests/Moav.Application.Tests/Live/RoutingTests.cs`, `tests/Moav.Contracts.Tests/Subscriptions/DeliveryTests.cs`)**: Added comprehensive test suites using `FakeTimeProvider` and shared timelines covering validation, isolation, snapshot generation, replacement behavior, queue bounding, and duplicate/late/quality-filtered delivery.

### Notes (Non-Blocking)
- Remember to update `Moav.slnx` and `Directory.Packages.props` (or project references) if any new projects/packages were introduced, as per instructions.
