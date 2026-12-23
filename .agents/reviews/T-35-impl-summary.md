Implemented **T-35** and left the changes uncommitted.

| Acceptance criterion | Result |
|---|---|
| Ordered ingestion | Offers one immutable occurrence after live commit, preserving final flags. Rejected reports remain diagnostic-only. |
| Independent recording | Bounded FIFO batching supports count and elapsed-time flushes. Tests verify live publication while storage is blocked and FIFO order after release. |
| Loss accounting | Records receipt-time gaps, marks unavailable evidence uncertain, and counts ingestion losses separately from recording losses. |
| Retry and observability | Capped retries use `TimeProvider` backoff. Status exposes committed position, lag, depth, waits, overflows, retries, failures and unresolved shutdown counts. |
| Controlled-time testing | Covers disabled recording, timer and count flushes, graceful completion, cancellation, retry exhaustion and deadline expiry. |
| Repository constraints | Only four owned files changed. No new projects or packages required. |

**Verification**
- Release builds for `Moav.Application` and `Moav.Application.Tests` passed with zero warnings and errors.
- All **285 tests passed**.
- Both project formatting checks passed.
- No npm work was involved.

Changed files are `IngestionProcessor.cs`, `IngestionChannel.cs`, `HistoryRecorder.cs` and `RecorderTests.cs`. Neither shared project configuration file was modified.