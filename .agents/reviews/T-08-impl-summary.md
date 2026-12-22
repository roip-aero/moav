Fixed all five T-08 review findings and added regression tests for each.

Changed four files:
- `src/Moav.Client/CommunicationClient.cs`
- `src/Moav.Client/Internal/SignalSubscription.cs`
- `tests/Moav.Client.Tests/HubFaultTests.cs`
- `tests/Moav.Client.Tests/SubscriptionHandleTests.cs`

**Verification passed**
- Release builds for both projects with zero warnings and errors.
- All 119 tests passed three consecutive times.
- `dotnet format --verify-no-changes` passed for both projects.

Only the four owned files were modified. Changes remain uncommitted.