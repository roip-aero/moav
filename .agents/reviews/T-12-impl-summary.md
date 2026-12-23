Fixed the remaining T-12 review blocker.

- `SignalSubscription.cs` now generates a unique 32-character wire ID per subscribe attempt.
- `CommunicationClient.cs` maps wire IDs directly to subscriptions without parsing caller IDs.
- `SubscriptionTests.cs` adds a Kestrel regression test covering 256-character IDs, live delivery, and original ID preservation. Confirmed it failed before the fix.

**Verification**

| Check | Result |
|---|---|
| Release builds | 0 warnings, 0 errors |
| Tests, three consecutive runs | 155/155 passed each |
| Format verification | Both projects passed |
| Git diff check | Passed |

All changes remain uncommitted and confined to the authorized directories.