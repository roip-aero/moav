Implemented T-47 in the working tree, including CSV and ZIP streaming, fixed committed boundaries, retention interruption handling, two-export concurrency limits, and regenerated OpenAPI types.

**Verification**

- Release builds and .NET formatting passed.
- Application tests passed, 362/362.
- All nine new export tests passed.
- Gateway tests passed, 176/177. The existing aggregate cancellation test timed out at `HistoryCancellationTests.cs:140`. I reproduced it with the original history endpoint code. That test is outside the assigned ownership.
- npm lint, formatting and tests passed.

Exports use 256-row pages. ZIP metadata is capped at 10,000 distinct stream/revision pairs to bound memory.

No new projects or packages are needed. No commits were made.