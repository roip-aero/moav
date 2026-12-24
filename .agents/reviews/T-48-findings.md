### F1. RecordedHistoryIsAccessibleWithoutAHub is timing-dependent (1 failure in 3 runs under load; 0 in 14 runs without load)
`tests/Moav.Client.Tests/HistoryTests.cs` (about lines 90 to 110) failed once with:
`MoavApiException: The gateway returned 400 BadRequest (VALIDATION_FAILED): Narrow the interval or increase the limit to fit all results.`
- **What happens:** under CPU load, the live provider records more samples in the queried interval than the test's query `limit` allows. A query shape that rejects truncation, such as an aggregate or a mode without cursors, then returns 400 instead of a page.
- **Fix:** make the test deterministic. Pin the query interval to the samples the test waits for, or page with the cursor, or use a limit large enough for the worst case. If the SDK should surface this as a typed error or page automatically, fix the SDK and test that behaviour.
- **Prove it:** run the filtered test 20 times in a row, and the full Moav.Client.Tests suite 3 times, with 0 failures.
