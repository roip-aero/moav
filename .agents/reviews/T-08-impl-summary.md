T-08 integration is complete against the merged T-07 gateway.

- Removed synthetic acknowledgements and isolated fault injection in dedicated negative tests.
- Added real gateway overflow coverage for `DeliveryGap` and verified subscription cleanup.
- Corrected ETag validation and tightened the shutdown timeout.

**Verification**

| Check | Result |
|---|---|
| Release builds | 0 warnings, 0 errors |
| Test run 1 | 106/106 passed |
| Test run 2 | 106/106 passed |
| Test run 3 | 106/106 passed |
| Format verification | Both projects passed |

Changed six files, all within the permitted SDK and test directories. No gateway or shared project files were modified. Changes remain uncommitted.