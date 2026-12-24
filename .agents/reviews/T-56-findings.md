APPROVED

### Summary of T-56 Implementation
- **Composition & Configuration**: Configured `Requests` options with rigorous range and path validation (preventing shared paths with history or invalid file names) and `--validate-config` support without starting background workers.
- **Request Ledger & Runtime**: Integrated independent request ledger (`SqliteRequestLedger`), admission service, workers, retention maintenance, and graceful startup/shutdown orchestration (reconciliation before dispatch, draining within deadlines).
- **Graceful Degradation**: Unavailable ledger correctly isolates request features with 503 responses while leaving telemetry and health probes fully functional; read-only providers serve telemetry with empty operation discovery; no-provider mode exposes only probes.
- **SignalR Request Subscriptions**: Added `SubscribeRequests` to communication hub supporting request IDs, correlation IDs, and `all` filters. Enforced atomic validation, connection-scoped subscription and filter ID limits, duplicate checks, and robust cleanup on unsubscribe and disconnect.
- **Notification & Backpressure**: Implemented `RequestNotificationBroker` with bounded per-subscription queues, overflow detection (`queueOverflow`), slow consumer handling (`slowConsumer`), and `DeliveryGap` notification.
- **Observability & Metrics**: Added `Moav.Gateway.Requests` meter tracking accepted, rejected, timed-out, and indeterminate outcomes with bounded cardinality status tags.
- **Testing**: Comprehensive test suites verifying real SQLite persistence, recovery, retention, configuration validation, subscription filtering, concurrency, and backpressure behavior.
