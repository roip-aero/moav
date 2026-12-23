APPROVED

All acceptance criteria for task T-17 have been fully satisfied:
- **Connection Notifications**: Implemented `onConnectionStateChange` with microtask-queued distinct transitions, listener error isolation, removal function, documentation in `packages/client/README.md`, and robust unit tests in `packages/client/test/review.test.ts`.
- **Changelog**: Created `packages/client/CHANGELOG.md` documenting caller-visible changes for T-13, T-15, and T-17.
- **Decimal Validation**: Added shared boundary fixtures (`packages/client/test/fixtures/decimal.json`) matching C# gateway rules (`SignalValueValidator.cs`) precisely, integrated into `round4.test.ts`.
- **Subscription Diagnostics**: Included both user-facing `subscriptionId` and `wireId` in SDK log context (`subscriptionContext`), verified by tests.
- **Unconfirmed Cancellation**: Implemented the narrower fix freeing the public subscription handle immediately while preserving the wire route reservation until acknowledgment or epoch end.
- **Timer Management**: Added `scheduleTimeout` to unref Node timers across REST transport and delay helpers, verified in tests.
- **Catalog Caching on Reconnect**: Avoided redundant catalog fetches across reconnects when `adapterInstanceId` and catalog `revision` remain unchanged.
- **Testing & Quality**: Added comprehensive regression tests covering all new behaviors, with clean architecture and robust separation of concerns.
