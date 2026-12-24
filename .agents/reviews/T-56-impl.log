T-56 is implemented, with one Gateway test still failing: a T-55 test I'm not allowed to edit, which this task makes obsolete.

**Needs your action**
1. **Failing test:** `RequestSubmissionApiTests.HostWithoutRequestServicesReportsThemUnavailable` expects the default host to have no request services, so it wants 503 and now gets 202. I suggest deleting it; my `UnavailableLedgerClosesAdmissionAndLeavesTelemetryUsable` covers the 503 path.
2. **Fixture defect:** `contracts/fixtures/requests/operations-catalog.json` leaves `readings.y` out of the report schema, so with that catalog every synthetic report is rejected and there is no live telemetry. Add `"y": { "type": "number" }` under `readings.properties`, ideally before the SDK tasks. My one test that needs both uses a corrected temporary copy.

**By acceptance criterion**
- **Composition and configuration:** the provider's operation port, ledger, admission, dispatcher and daily-retention purge are composed. Invalid `Requests` settings fail `--validate-config` with their option path, without creating a database.
- **Read-only, unavailable ledger, no provider:** a read-only provider lists no operations and keeps serving telemetry. A bad or foreign ledger file gives 503, shows readiness as `Degraded` and is left untouched. No-provider mode exposes only probes.
- **Recovery and shutdown:** interrupted work is reconciled before dispatch starts. Handlers get 10 of the 15 shutdown seconds. Work that may already have run becomes `indeterminate` and is never rerun. Tests use real SQLite files.
- **`SubscribeRequests`:** filters by request IDs, correlation IDs or all. IDs are shared with signal and report subscriptions on the connection, and unsubscribe or disconnect releases them.
- **Notifications:** clients get only matching committed revisions, with no input or result bodies, and REST is already at that revision or later.
- **Slow consumers and metrics:** a full queue sends `DeliveryGap` (`queueOverflow`, closed) without stalling execution or other subscribers. The new `Moav.Gateway.Requests` meter covers acceptance, rejection, duration, timeout and indeterminate outcomes.

**Choices to check**
- The ledger defaults to `requests.db`, relative to the working directory, as history does. Existing test hosts set no path, so they now share one in the test output folder.
- Defaults I picked, all configurable: 32 request subscriptions and 500 filter IDs per connection, and a queue of 256 notifications.

**Results (Release)**

| Check | Result |
| --- | --- |
| Gateway tests | 265 passed, 1 failed (above), 1 skipped |
| New request tests, two repeat runs | 31 of 31 passed both times |
| Application tests | 570 passed |
| Architecture tests | 47 passed |
| `@moav/client` tests, including the OpenAPI drift check | 562 passed, 1 skipped |
| Build, `dotnet format`, `--validate-config` | clean |

I did not run `npm run lint` or `format:check`, since no npm files changed. There was no `T-56-findings.md` to address.

**Files** (nothing committed)
- **New:** `Application/Requests/Notifications/`; in the Gateway, `RequestOptions`, `RequestRejectionFilter`, `RequestMetrics`, `GatewayLedger`, `RequestPublisher`, `RequestRuntime` and `SubscriptionDispatcher.Requests`; tests under `Requests/Hosting` and `Requests/Subscriptions`.
- **Changed:** `GatewayComposition`, `ProviderComposition`, `ProviderReadinessCheck`, `CommunicationHub`, `SubscriptionDispatcher`, `ProviderHostedService` and `appsettings.json`.

No new projects or packages are needed.
