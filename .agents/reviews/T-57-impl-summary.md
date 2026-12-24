Implemented T-57 in `src/Moav.Client` and `tests/Moav.Client.Tests`.

- Added operation discovery, idempotent submission, execution, recoverable request handles, lifecycle queries, cancellation and shared SignalR watches.
- Added 11 tests covering terminal outcomes, lost acknowledgements, notification ordering, reconnect recovery and cleanup.

**Verification:** Both Release builds passed with zero warnings. Formatting checks passed. The client suite passed with 311 tests successful, zero failures and one existing parity test skipped.

No new projects or packages are required. No npm files changed. Changes remain uncommitted, and both protected shared files are untouched.