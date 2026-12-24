Implemented T-60 in two files.

- `AggregateHistoryEndpoints.cs` now honors both the bound cancellation token and active `RequestAborted` token, checking cancellation after each page read.
- `HistoryApiTests.cs` adds a regression test that failed before the fix and passes afterward.

The original failing test remains unchanged. Its reported timeout did not reproduce locally before the fix.

**Verification passed**
- Release builds — zero warnings and errors.
- Gateway — 168 tests passed, three consecutive runs.
- Application — 362 tests passed, three consecutive runs.
- `dotnet format` — clean.

No npm changes, solution edits, or commits. Changes remain in the working tree.