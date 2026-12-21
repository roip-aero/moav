Fixed all four T-06 blockers and added 15 regression cases.

- Reject overlapping recursive schema branches.
- Enforce configured pointer depth and independently bound traversal depth.
- Reject NaN and infinite expected-range bounds.
- Reject unsupported named anchors and references before schema compilation.

Changed four Application catalog files and `CatalogSchemaPathTests.cs`.

**Verification passed**

| Check | Result |
|---|---|
| Release builds | 0 warnings, 0 errors |
| Application tests | 220 passed |
| Domain tests | 33 passed |
| Formatting | Both changed projects passed |
| `git diff --check` | Passed |

No npm files changed. Changes remain uncommitted in the working tree.