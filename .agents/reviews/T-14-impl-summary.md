Implemented all nine T-14 findings (M1–M7 and L1–L2) with regression tests that reproduced the failures before their fixes.

Changed 12 files under `src/Moav.Client/` and `tests/Moav.Client.Tests/`. Preserved per-attempt nonce wire IDs and existing T-12/T-13 behavior.

**Verification**
- Release builds with warnings as errors — zero warnings, zero errors.
- All 176 tests passed three consecutive times.
- Both projects passed `dotnet format --verify-no-changes`.

No public API signatures changed. Timeout validation now rejects unsupported finite durations. No npm work was required.

Changes remain uncommitted in the working tree.