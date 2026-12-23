Implemented T-31 and fixed all three findings.

- **H6** — Reject changed schema definitions under existing IDs and versions.
- **M2** — Reject unreachable array indices through combinators and `$ref` siblings.
- **L1** — Allow literal `*` in schema references while rejecting signal extraction wildcards.

Updated four production files, three test files, and the negative conformance fixture. Each regression was reproduced before its fix.

**Verification passed**
- Four Release builds with zero warnings or errors.
- 292 tests passed on each of three runs.
- `dotnet format --verify-no-changes` passed for all four projects.
- `git diff --check` passed.

No npm files changed. `Moav.slnx` and `Directory.Packages.props` remain untouched. Changes are uncommitted.