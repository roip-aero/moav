Implemented all five T-76 findings across 15 authorized files, with deterministic regression tests that failed before each fix.

- SQLite request lists now avoid loading payloads.
- Provider output enforces the depth-32 ceiling.
- Nullable schemas support nested `allOf` and local references.
- Equivalent numeric inputs produce identical synthetic results.
- Acceptance timestamps and deadlines are finalized inside the SQLite transaction.

**Verification passed**

| Check | Result |
|---|---|
| Release builds | 6 projects, zero warnings |
| .NET tests ×3 | 923 passed, 1 skipped per run |
| npm tests ×3 | 629 passed, 1 skipped per run |
| .NET formatting, ESLint, Prettier | Passed |

The skipped tests require the separate parity harness. The ownership constraint was preserved by keeping shared ports unchanged, which requires forwarding adapters to preserve request object identity.

`Moav.slnx` and `Directory.Packages.props` remain untouched. All changes are uncommitted.