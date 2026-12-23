Implemented T-20 in `src/Moav.Gateway/` and `tests/Moav.Gateway.Tests/`.

- Faulted gateways reject subscriptions with `PROVIDER_UNAVAILABLE`.
- Shutdown cancels and awaits acknowledgement and snapshot initialization.
- Provider stop, release, and disposal share the 15-second deadline.
- REST descriptor collections support case-insensitive search.
- SignalR request rejections log at Information level.

`StopAsync` was already idempotent. Existing regression tests confirmed repeated and concurrent calls are safe.

**Verification:** Both Release builds passed with zero warnings and errors. All 123 tests passed three consecutive times. Both formatting checks passed.

No npm files changed. Changes remain uncommitted.