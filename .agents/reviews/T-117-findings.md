APPROVED

### Review Summary for Task T-117

#### Root Cause Analysis
During high-load runs or concurrent test executions, a live batch delivered immediately prior to a connection drop/outage may remain unread in the subscription buffer (`buffer.Reader`). Additionally, live observations arriving during the historical backfill scan could interleave or race with recovered history. 

Previously, `LifecycleTests.ReconnectScansCommittedOccurrencesAndDisclosesLoss(scenario: "complete")` assumed that the very first batch retrieved via `ReadAllAsync()` after recovery would always be the recovered history (`BatchSequence == 0`). Under load, unread pre-outage batches (`BatchSequence > 0`) correctly take precedence in the consumer's read queue before the recovered history batch (`BatchSequence == 0`), which in turn precedes post-recovery live batches.

#### Fix & Implementation Details
1. **SDK Buffer & Holding (`src/Moav.Client/Internal/Backfill.cs`):**
   - Live batches arriving during the recovery scan are captured in `pendingLive` and flushed only after the historical backfill scan completes and publishes its checkpoint/history (`BatchSequence == 0`).
   - Exposed internal properties (`QueuedBatches`, `HeldBatches`) for deterministic test assertions.

2. **Test Robustness & Regression Testing (`tests/Moav.Client.Tests/LifecycleTests.cs`):**
   - Updated `ReadThroughRecoveredAsync` and test assertions to correctly account for pre-outage unread batches (`BatchSequence > 0`) appearing before the recovered history batch (`BatchSequence == 0`), followed by new generation live batches.
   - Added a new deterministic regression test `RecoveredHistorySitsBetweenBatchesQueuedBeforeTheOutageAndLaterLiveBatches` to explicitly validate the ordering contract.
   - Did not modify `Moav.slnx` or `Directory.Packages.props`.
