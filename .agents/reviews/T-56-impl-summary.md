The failing test is fixed, and all verify steps now pass. I went with **(b)**: the composed runtime always registers request services, so `register: false` no longer produced a host without a ledger.

**The fix (test files only)**
- `RequestGatewayFactory`: `register: false` is now `ledgerAvailable: false`. That host keeps the production services and points `Requests:Path` at a file that isn't a database. The other hosts give the production runtime its own temporary ledger.
- `RequestSubmissionApiTests`: the test is now `HostWithAnUnusableLedgerReportsRequestsUnavailable`. It still asserts 503 `LEDGER_UNAVAILABLE` for submit, list and cancel, and a working operations list. It also checks that the unusable file is left unchanged.

**Verification (Release)**

| Check | Result |
|---|---|
| Gateway tests, 3 runs | 266 passed, 0 failed, 1 skipped each run (the parity host test, which runs through `scripts/m4-parity.mjs`) |
| Application tests, 3 runs | 570 passed each run |
| Architecture tests, 3 runs | 47 passed each run |
| `dotnet format --verify-no-changes` (Gateway, Gateway tests, Application) | clean |

There was no npm work and no `T-56-findings.md`.

**Acceptance criteria** (covered by the passing tests in `Requests/Hosting`, `Requests/Subscriptions` and `Requests/Api`)
- **Composition and configuration:** the composed runtime executes accepted work. Invalid `Requests` settings are rejected with their option path, a ledger file shared with history is refused, and validation starts no workers.
- **Degraded modes:** a read-only provider keeps serving telemetry with empty operation discovery. An unavailable ledger returns 503 while telemetry stays usable. No-provider mode exposes only probes and creates no ledger.
- **Startup, shutdown and recovery:** shutdown accounts for running work, and the next start resumes queued work. Work that may have run is never re-executed, and expired terminal requests are purged.
- **`SubscribeRequests`:** filters are validated atomically, identities are shared per connection, and unsubscribe and disconnect release registrations.
- **Notifications:** clients receive only matching committed revisions, including progress.
- **Overflow and metrics:** a blocked consumer gets an explicit loss signal without stalling execution or other subscribers. Metrics distinguish request outcomes without high-cardinality labels.
- **Projects and packages:** the orchestrator has nothing to add to `Moav.slnx` or `Directory.Packages.props`.

Nothing is committed; the changes are in the working tree.
