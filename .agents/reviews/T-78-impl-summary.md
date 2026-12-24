Both parts of M8 are fixed, and all verify commands pass. Nothing is committed.

**Acceptance criteria**

1. **Finding fixed, with deterministic tests**
   - **Pruning after 500 completions:** there's now a test for it. The fix already existed, so the test passes on the old code. I checked that it fails when the 500-completion trigger is disabled.
   - **Failures during the periodic scan:** a transient one (lost connection or retryable HTTP status) no longer faults the watch immediately. The failed read is tried up to 3 times, with 100 ms and 200 ms pauses. After the third failure the watch faults with the typed `MoavConnectionError` or `MoavApiError`.
   - **What doesn't retry:** non-retryable statuses such as 400, and errors from your callback, still fault at once. Disposing the watch stops the retries.
   - **Before the fix:** the 4 retry tests failed, and they pass now.

2. **No regressions**
   - `npm test` passed 3 times (581 passed and 1 skipped, then 59 passed).
   - `dotnet test --solution Moav.slnx -c Release` passed 3 times (1581 passed, 3 skipped, 0 failed).
   - `dotnet build`, `dotnet format --verify-no-changes`, `npm run lint` and `npm run format:check` are clean.

3. **Protected files:** `Moav.slnx` and `Directory.Packages.props` are untouched. The only changes are in `packages/client/src/request-watch.ts` and `packages/client/test/requests.test.ts`.

**Judgement calls to check**
- **"Existing retry policy":** each REST read already retried under the client's `retry` settings, so a single blip didn't fault a watch with default settings. The watch can't read those settings without editing `client.ts`, which I don't own. I added a fixed 3 attempts on top, so with defaults one read can make up to 9 HTTP calls, and `maxAttempts: 1` doesn't turn off the watch's own retries.
- **Other scans:** only the periodic scan retries this way. Scans after a notification gap or reconnect behave as before.

I couldn't read `.agents/GOAL.md`, because it's outside the folders this session can access. I worked from the findings, the fix-check review and the binding decisions in `architecture.md`.
