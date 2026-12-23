Implemented T-18 in five files within the owned provider and test directories.

- `StartAsync` now propagates synchronous timer creation failures.
- Fixed both `TimerPrecisionTests` synchronization races.
- Replaced continuous 1 ms polling with exponential backoff, capped at one second.
- Added deterministic regression tests and verified they fail before their respective fixes.

**Verification:** Both Release builds passed with zero warnings. All 55 tests passed three consecutive times. Formatting and `git diff --check` passed.

No review findings file existed. No npm changes were needed. Changes remain uncommitted.