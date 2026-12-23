Implemented T-32 and addressed all four findings (H1, M1, M5, M6).

- `ReportPump.cs` accepts trusted, origin-scoped session confirmations at admission.
- `LiveState.cs` advances confirmed sessions while preserving duplicate suppression.
- `IngestionProcessor.cs` rejects malformed JSON strings without interrupting ingestion.
- Updated three test files with deterministic regression coverage, including concurrent snapshot commits under saturation.

**Verification passed**

| Check | Result |
|---|---|
| Release builds | 0 warnings, 0 errors |
| Application tests | 258 passed × 3 |
| Provider conformance tests | 64 passed × 3 |
| `dotnet format` | Clean |
| `git diff --check` | Clean |

No npm changes were required. All six modified files are within the assigned scope. `Moav.slnx` and `Directory.Packages.props` remain untouched.

Changes are uncommitted in the working tree.