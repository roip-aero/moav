T-65 is done. The L1 gap was in test coverage, not the gateway: the new test passes against the unchanged dispatcher, so no product code changed.

**Per acceptance criterion:**

1. **Fix every finding, with a deterministic regression test: done.**
   - `tests/Moav.Gateway.Tests/Delivery/LatestCoalescingTests.cs` drives the real hub, ingestion and `DeliverAsync` on a fake clock. It emits at 0, 50, 99, 100 and 199 ms, and checks the exact observations delivered at 100 and 200 ms.
   - `contracts/fixtures/latest-timeline/v1.json` is the timeline both languages read.
   - `packages/client/test/delivery.test.ts` no longer spawns `dotnet`. It checks that the TypeScript client passes on those batches and doesn't count coalesced observations as loss. It doesn't test dispatcher timing; the C# test does that.
   - `packages/client/test/LatestTimeline/` is deleted.
   - **Fails when broken:** I temporarily shortened the Latest interval by 1 ms in `SubscriptionDispatcher.cs`. The test failed (expected 100 ms, got 99 ms), and I then reverted the change.

2. **No regression: passed for the projects I ran.**

| Check | Result |
|---|---|
| Gateway test project build (`-c Release`) | 0 warnings, 0 errors |
| Gateway tests, 3 runs | 185/185 each time |
| `dotnet format --verify-no-changes` on that project | clean |
| `npm run lint` and `format:check` | clean |
| `npm test`, 3 runs | 555/555 (client) and 59/59 (demo) each time |

3. **`Moav.slnx` and `Directory.Packages.props`: not edited.**

**Needed at merge:** `Moav.slnx:12` still lists the deleted `LatestTimeline.csproj`, so remove that entry. Solution-wide build, test and format will fail until then, and I didn't run them.

**One assumption in the new test:** to know when the delivery loop has started waiting, it watches for timers of 100 ms or less on the fake clock. Only the delivery loop creates those today. If the gateway later adds another short timer, the test will need a narrower signal.

Nothing is committed.
