T-69 is not fully verified: `dotnet pack` needs an approval this session couldn't give, so it never ran. Everything else passes. Please run this yourself:

```
dotnet pack src/Moav.Client/Moav.Client.csproj -c Release -p:PackageOutputPath=artifacts/m6/dotnet
```

| Verify command | Result |
| --- | --- |
| `dotnet build` (Client, Release) | Passed, 0 warnings |
| Client tests | 400 passed, 0 failed, 2 skipped (both are run by TypeScript or script drivers) |
| Architecture tests | 104 passed |
| `dotnet format --verify-no-changes` (both projects) | Clean |
| `dotnet pack` | **Not run** |

**Fixed this round:** strict validation accepted values the gateway rejects, because the SDK ignored the schema's `format` keyword.
- The SDK now checks `date-time`, `date`, `time`, `uuid`, `ipv4`, `decimal` and the integer formats, with tests comparing its verdicts to the gateway's on chosen edge cases.
- For the other formats the gateway enforces (email, hostname, URI, `ipv6` and others), and for a `date-time` with a leap second, it throws `MoavCompatibilityException` instead of passing the value. Typed reads of such reports therefore fail in C#; raw reads still work. The README lists them.
- TypeScript (T-70) was planned with `ajv-formats`, so compare the two SDKs on these formats.

**By acceptance criterion**

| Criterion | Status |
| --- | --- |
| SDK-01: current reports, schemas, catalog search, typed consumption, REST before connect, DI | Implemented and tested |
| VAL-01/SDK-02: parity fixtures, checked accessors, strict validation | Implemented and tested, with the `format` limits above |
| SDK-02: bounded cache | Tests cover eviction, isolation, stale and refresh behaviour, release and authoritative REST reads |
| REC-01: recovery | Tests cover the snapshot on the handle, live-only, overlap, catalog change, removed stream, incomplete coverage and cancellation |
| SDK-02: retries, deadlines, reconnect schedule, four historical reads, disposal | Tests pass |
| SDK-01/02: M5 APIs, distinct exceptions, documentation | Existing M5 tests pass, with two assertions updated for the new exception type; README and changelog updated |

**For the orchestrator**
- **Packages and projects:** none to add. `Corvus.Json.Validator` was listed for this task, but the SDK uses its own validator, so consumers don't need runtime code compilation.
- **API changes:** `ICommunicationClient` has new members, and a current value that contradicts its declared type now throws `MoavValidationException` instead of `MoavConnectionException`.
- **Untracked file:** `src/Moav.Client/Internal/SchemaFormats.cs` is new, so include it when committing. The changes are in the working tree, uncommitted.
