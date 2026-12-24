APPROVED

### Review Summary

Task T-78 implementation successfully addresses finding M8 and its related resilience risk for broad request watches in the TypeScript client:

1. **Pruning Trigger (`request-watch.ts`):**
   - Automatically schedules a periodic scan after 500 terminal completions on a continuously connected watch (`++this.#completedSinceScan >= 500`), clearing outdated terminal entries that have been purged by retention.
   - Distinctly tracks `#periodic` vs manual scan triggers.

2. **Transient Resilience (`request-watch.ts`):**
   - Introduced `retryTransient` with exponential backoff and `PERIODIC_SCAN_ATTEMPTS = 3` for listing and individual detail reads during periodic scans, preventing transient 503/connection errors from permanently faulting healthy connected watches.
   - Correctly propagates non-retryable status codes (e.g. 400) or exhausted attempts as typed `MoavApiError`/`MoavConnectionError`.

3. **Test Coverage (`requests.test.ts`):**
   - Added comprehensive, deterministic tests covering the 500-completion purge cycle, periodic scan retry behavior with faked timers, exhaustion faulting, and disposal cancellation.

4. **Compliance:**
   - No prohibited files (`Moav.slnx`, `Directory.Packages.props`) were modified. Changes are strictly confined to `packages/client`.
