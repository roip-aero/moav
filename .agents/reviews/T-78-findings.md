### M8. TypeScript broad request watches retain completed identities indefinitely

**Remaining gap:** The original scenario is a dashboard that stays connected, with no reconnect or notification gap. Only the 500-completion trigger at `request-watch.ts:210-217` handles that case, and no test reaches it. Removing or breaking the counter would leave the current tests passing.

**Minimal fix:** Add a fake-hub test to `requests.test.ts`:

1. Open an `{ all: true }` watch.
2. Emit 500 terminal notifications with distinct request IDs and consecutive `batchSequence` values, so no gap scan occurs.
3. Make the request listing return nothing, as if retention had purged the records.
4. Assert that a second listing scan happens after the 500th completion.
5. Notify the first ID again with the next sequence and assert that the callback receives it again, which shows the entry was pruned.

**Related risk to check while there:** this periodic scan lists every page of requests. If one of those reads fails, the error reaches `fail()` (`request-watch.ts:219-220`) and the watch is permanently faulted. Before this fix, a connected watch scanned only after a gap or reconnect. Consider retrying a failed periodic scan instead.


Also fix the related risk above: a transient listing failure during the periodic scan must not permanently fault the watch. Retry with backoff and surface a typed error only after the existing retry policy is exhausted, with a test.
