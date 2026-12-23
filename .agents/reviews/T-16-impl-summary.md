Implemented T-16 in six files under `src/Moav.Client/` and `tests/Moav.Client.Tests/`.

- Added the changelog and documented timeout limits.
- Correlated caller and wire subscription IDs in logs, scopes, and Activity tags.
- Made scope forwarding exception-safe.
- Replaced the GC-dependent M4 regression test with deterministic fault observation. The production fault observer was already present.

**Verification:** Both Release builds passed with zero warnings. All 178 tests passed three consecutive times. Both format checks and `git diff --check` passed.

No T-16 findings file existed. No npm files changed. Changes remain uncommitted.