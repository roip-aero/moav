T-84 is implemented in both SDKs and all the checks pass. Changes are uncommitted in the working tree, and all are inside the files I own. There was no findings file to address.

**By acceptance criterion**

| Criterion | What was done |
|---|---|
| **SDK-01** (reads and subscription) | C# has `GetSystemHealthAsync`, `GetProviderStatusAsync`, `GetSystemDiagnosticsAsync` and `SubscribeHealthAsync`. TypeScript has `getSystemHealth`, `getProviderStatus`, `getSystemDiagnostics` and `subscribeHealth`. Both handles support unsubscribe and dispose. |
| **Shared fixtures** | Both SDKs parse `contracts/fixtures/health/`, including unknown fields and an unknown `exampleCache` component, and reject the same invalid bodies. TypeScript validates responses at runtime. |
| **SUB-01** (reconnect) | Each handle registers again on its own, then reads `/system/health`. An unchanged state isn't repeated, and a REST answer overtaken by a newer event is dropped. |
| **SDK-02** (independence, no leaks) | Disposing or cancelling one handle leaves other health handles and signal subscriptions working. The C# tests show the real gateway holds no registrations after client disposal; the TypeScript tests check this against a fake hub. |
| **Slow or throwing callbacks** | Each handle keeps at most one waiting state, the newest. A blocked or throwing callback affects only its own handle and doesn't hold up disposal. |
| **Compatibility and docs** | New `ICommunicationClient` members have default implementations, so existing implementers still compile. No synthetic names are hard-coded in either SDK. Both READMEs and changelogs are updated. |

**Test results**
- **Build and format:** the Release build has 0 warnings, and `dotnet format --verify-no-changes` is clean for both C# projects.
- **C# tests:** 417 passed, 2 skipped, 0 failed.
- **npm:** `lint` and `format:check` are clean. `npm test` passed: client 708 passed and 1 skipped, demo 59 passed.

**Files**
- **New:**
  - `src/Moav.Client/HealthClient.cs`, `Internal/HealthSubscription.cs` and `Internal/HealthWire.cs`
  - `packages/client/src/health.ts`
  - `tests/Moav.Client.Tests/HealthTests.cs`
  - `packages/client/test/health.test.ts` and `health-gateway.test.ts`
  - `contracts/fixtures/health/`
- **Modified:**
  - `CommunicationClient.cs`, `KestrelGateway.cs` and the test `.csproj`
  - TypeScript `client.ts`, `index.ts`, `types.ts` and `validate.ts`
  - both READMEs and changelogs

**Behaviour to know about**
- **Unknown components:** TypeScript keeps them on the returned object, but C# ignores them because the shared contract type has no place for them. In neither SDK does a change to one alone trigger a notification.
- **Skipped states:** a slow consumer misses intermediate states. If health goes A → B → A while its callback is busy, it isn't told about B.
- **Gateway limit:** each handle uses its own gateway registration, so handles count against the per-connection subscription limit.

**For the orchestrator:** no new projects or packages, so `Moav.slnx` and `Directory.Packages.props` need no edits. `docs/implementation/requirements.md` still lists health and diagnostics as open under SDK-01; I didn't own that file.
