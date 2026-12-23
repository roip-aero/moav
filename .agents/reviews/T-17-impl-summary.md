Implemented T-17. All changes are uncommitted and confined to `packages/client/`.

- Added typed `onConnectionStateChange()` notifications, documentation, and regression tests.
- Added subscription log context with both public and wire IDs.
- Replaced connection retirement on cancellation with immediate public-ID reuse. Only the wire route remains reserved until confirmation or connection termination, preserving late-acceptance cleanup without reintroducing T-15’s ID leak.
- Unreferenced SDK timers and eliminated redundant catalog fetches when the adapter and revision match.
- Created `CHANGELOG.md` and shared decimal boundary fixtures. Decimal validation already matched the gateway’s unrestricted precision, scale, and magnitude rules.

| Verification | Result |
|---|---|
| SDK build | Passed, zero warnings |
| Lint and formatting | Passed |
| SDK tests | 440 passed × 3 |
| Demo tests | 58 passed × 3 |
| Real gateway integration | Passed × 3 |

No `.csproj` exists in the owned directory, so standalone .NET checks were inapplicable. The root npm runner emitted an existing `DEP0190` warning outside the permitted scope.