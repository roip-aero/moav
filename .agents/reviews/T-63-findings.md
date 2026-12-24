### C1. Numeric aggregation can exhaust gateway memory

**Location:** `src/Moav.Application/History/Queries/NumericAccumulator.cs:85–95,115–118`

A floating-point observation with an extremely small exponent can pass finite-number validation. The accumulator then reparses its original decimal representation and expands the exponent into a potentially million-digit average. A query covering thousands of such buckets can exhaust memory before serialization. The expensive `BigInteger` operations also lack cancellation checks.

This violates T-45's bounded scan and cancellation requirements.

**Minimal fix:** Bound the supported precision and scale for aggregation, normalize floating-point inputs according to their declared type, and reject excessive precision explicitly. Preserve exact integer and decimal representations. Add extreme-exponent and cancellation tests.

### H1. Real gateway coverage prevents ordinary reconnect backfill

**Location:** `src/Moav.Gateway/Runtime/HistoryRuntime.cs:103–111`, `src/Moav.Infrastructure.Sqlite/Writing/Recording.cs:115–117`, `packages/client/src/recovery.ts:35–40`, `src/Moav.Client/Internal/Backfill.cs:139–148`

The gateway advances durable continuity evidence once a minute. Both SDKs request coverage ending at the current reconnect time. Between checkpoints, SQLite reports that interval as unknown, even when the recorder is healthy and all relevant observations have committed.

TypeScript immediately abandons backfill and requests a snapshot. C# marks recovery incomplete. The mocked recovery tests supply complete coverage directly, concealing this integration failure.

**Minimal fix:** Establish a safe recorder checkpoint for the requested recovery boundary before evaluating coverage, or wait for sufficient positive evidence within a bounded deadline. Test reconnect against the actual SQLite recorder between maintenance ticks.

### H7. Gateway replacement can revive a sealed subscription without reinitializing it

**Location:** `src/Moav.Gateway/Hubs/SubscriptionDispatcher.cs:450–453,511–522`, `src/Moav.Application/Live/LiveState.cs:328–354,420–450`

After overflow, the dispatcher seals the queue and awaits delivery of the closing gap. The registration remains eligible for replacement during that wait.

If an update retains an existing stream, observations committed after sealing are ignored. The replacement treats that stream as retained and omits it from its snapshot. Those observations are absent from both the recorded loss count and the replacement snapshot.

**Minimal fix:** Atomically mark the registration as closing before sealing it. Reject replacements of closing registrations and require fresh initialization. Exercise both signal and report updates with the closing gap send blocked.

### M3. Pagination metadata can describe data beyond the pinned boundary

**Location:** `src/Moav.Gateway/Api/RawHistoryEndpoints.cs:92–120`

Continuation requests recompute availability and coverage using the latest database state, then replace only `CommittedPosition` with the original cursor boundary.

A later commit can extend the available interval or alter coverage while remaining excluded from the returned observations. Consumers receive metadata combining two different database states.

**Minimal fix:** Preserve boundary-consistent metadata throughout traversal, or expose current recorder metadata separately from the pinned query metadata. Assert metadata consistency during concurrent late writes.

### M4. Unrelated retention invalidates long-running exports

**Location:** `src/Moav.Application/History/Export/HistoryExport.cs:19–25,33–35,96`

The export compares a database-wide retention generation after every page and again after writing the final CSV row.

An export of the newest five minutes can fail when the minute maintenance sweep deletes unrelated hour-old records. Under steady-state retention, sufficiently long exports may repeatedly fail despite every selected observation remaining available.

**Minimal fix:** Track whether retention affected the pinned selection and remaining required context. Add a blocked-output test where maintenance removes unrelated records and the export must still complete.

### M5. Scoped ZIP exports disclose unrelated provider loss details

**Location:** `src/Moav.Application/History/Export/HistoryExportBundle.cs:118–128`, `src/Moav.Gateway/Api/HistoryEndpoints.cs:110–115`

The ZIP manifest embeds recorder-wide metadata, including unfiltered gap records. Selecting provider A can disclose provider B's identifier, loss counts and gap timestamps. The manifest's contextual disclosure covers additional parent payload fields only.

This conflicts with `history.md` §Retention and export, which limits exports to selected data and disclosed context.

**Minimal fix:** Filter or redact unrelated provider details while preserving conservative overall continuity. Declare the coverage scope explicitly and test a selected provider alongside an unrelated provider's recording gap.

### M7. Aggregate queries can abandon their original committed boundary

**Location:** `src/Moav.Gateway/Api/AggregateHistoryEndpoints.cs:45–51,104–107`

When retention changes during an aggregate scan, the retry obtains fresh metadata and a new high-water mark.

A late observation committed during the original scan can enter the retry and change the peak, average or transition output. This contradicts T-45's original-high-water-mark acceptance criterion.

**Minimal fix:** Capture the committed boundary once before the retry loop. Keep that boundary on every retry and return an explicit retention failure if it can no longer be read safely.



Note on H1: fix the gateway and storage side here. The SDKs are fixed in parallel tasks; keep the documented REST contract stable. If a wire contract must change, regenerate packages/client/src/generated/rest.ts (npm run generate:openapi --workspace @moav/client).
