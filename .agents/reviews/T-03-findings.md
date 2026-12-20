- **Timestamp validation still accepts malformed input.** `src/Moav.Contracts/Serialization/UtcTimestamp.cs:43` uses `$`, which matches before a final newline in .NET. The subsequent permissive `DateTimeOffset.TryParse` can accept that trailing whitespace. Replace `$` with `\z` and add a regression test in `tests/Moav.Contracts.Tests/SerializationTests.cs` rejecting `"2026-01-01T10:00:00Z\n"`.

## Notes (non-blocking)

- `contracts/fixtures/a-overview/catalog.json:2` uses `demo-a-r1`, whereas the main architecture context specifies `demo-r1`. Align the fixture revision before downstream integration.
- `src/Moav.Provider.Abstractions/ProviderHealth.cs:64` retains a caller-owned collection. Apply `Snapshot.List` to prevent subsequent mutations from changing previously published health snapshots.
- Test-first chronology cannot be established from the uncommitted diff. This was a static, read-only review. No builds or tests were executed, and no files were edited.