Implemented T-19 across seven files in the two authorized projects.

- Bounded cumulative schema expansion across structural edges.
- Fixed `const`, enum type constraints, and enum compatibility across `anyOf` branches.
- Added producer-wait, subscription overflow, shutdown, and discarded-observation metrics.
- Added deterministic regression tests that reproduced the failures before implementation.

**Verification:** Both Release builds passed with zero warnings. All 228 tests passed three consecutive times. Both format checks and `git diff --check` passed.

No npm files changed. No commits made. Changes remain in the working tree.