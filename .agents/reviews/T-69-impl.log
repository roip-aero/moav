T-69 is implemented in the worktree and nothing is committed. `Moav.Client.Tests` passed three runs in a row (368 passed, 0 failed, 2 skipped), the Release build has no warnings or errors, and `dotnet format --verify-no-changes` is clean for both projects. There was no findings file to fix first and no npm work.

**By acceptance criterion**

- **SDK-01, reads and discovery:** added current-report reads, versioned schema retrieval, catalog search and stream resolution, and typed reads and subscriptions. REST works before `ConnectAsync`, and there is a new DI overload that takes your own `HttpClient`.
- **VAL-01 / SDK-02, types and validation:** the `sdk-parity` fixtures run against the real gateway. Typed consumers check type, schema identity and version, and the payload before exposing `T`. An invalid payload throws and releases the subscription.
- **SDK-02, cache:** optional and per client, with fixed capacity and least-recently-used eviction. Tests cover isolation, staleness, refresh after reconnect, release, and REST reads ignoring the cache.
- **REC-01, recovery:** tests cover the snapshot left on the handle, `LiveOnly`, a changed catalog revision and a removed stream. Existing tests cover overlap, incomplete coverage and cancellation.
- **SDK-02, resilience:** I added tests for cancelling one connect waiter, the four-read history limit and disposal during a pending retry. Existing tests cover the attempt limit, `Retry-After`, deadlines, same-key retries and the reconnect schedule.
- **SDK-01, handles, errors and docs:** the M5 handle tests still pass. There are new validation and resource exceptions, plus updated XML docs, README and changelog.

**Check these before merging**

- **Behaviour change:** a current value that contradicts its declared type now throws `MoavValidationException`, not `MoavConnectionException`. I updated the old tests to match.
- **Recovery and the fixture:** the report named `beyondBound` is outside the first history scan, as the fixture says. The SDK still delivers it as recovered, because it scans a second time to catch recording lag (`api.md` §Recovery). The TypeScript SDK should be checked for the same behaviour.
- **Raw report reads and subscriptions:** neither validates the full schema, and raw report subscriptions don't check signal types either. Typed ones check both, and `ValidateReportAsync` is available for raw data.
- **Schema validation:** the SDK has its own validator for the gateway's keyword set. `format` is not enforced, and anything it can't evaluate throws.
- **Test setup:** `ParityGateway.cs` plugs the fixture provider into the gateway by reflection over an internal interface, so renaming that interface breaks these tests.

**Files**
- **New in `src/Moav.Client`:** `CatalogClient.cs`, `TypedClient.cs`, `TypedContracts.cs`, `SignalTypes.cs`, `SignalCache.cs`, `Internal/SchemaValidator.cs`.
- **Changed in `src/Moav.Client`:** `CommunicationClient.cs`, `Exceptions.cs`, the DI extension, three files under `Internal/`, README and changelog.
- **New tests:** `ParityGateway.cs`, `SdkParityTests.cs`, `SdkFeatureTests.cs`, `SchemaValidatorTests.cs`.
- **Changed tests:** `ValueSemanticsTests.cs`, `SubscriptionHandleTests.cs`, and the `.csproj`, which now copies the fixtures.

**For the orchestrator:** no new projects or packages are needed.
