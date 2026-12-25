Test runs are going in parallel under load: four copies of the BFF project alongside the Gateway tests. I'll read the results when they finish.

Copy 4 passed 81/81 under load. Waiting for the others.

Copies 2, 3 and 4 finished with exit code 0 under load, so test (b) hasn't reproduced yet. Copy 1 and the Gateway load run are still going. Next I'll push the load harder on the walkthrough test alone.

Eight walkthrough copies and the Gateway tests are running. I'll check the results as they come in.

Running nine copies of the walkthrough with HTTP tracing, plus the Gateway tests, to catch the hang again. The leak-check fix for test (a) is done. Test (b) is reproduced, and its cause is still being confirmed.

Five of the nine traced runs have passed so far. Waiting for the rest.

The 16-copy run is in progress. I'll check it when it finishes.

That was the background Gateway load run finishing (it passed). Still waiting for the 16-copy walkthrough run.

Second round of 16 copies is running under load.

Two 16-copy processes are now running together. A failed one will leave the HTTP trace that shows which reconnect request hangs.

One of the two processes passed all 16. Waiting on the other.

Both failures are addressed and the five loaded runs passed. For each test, part of the root cause is inferred rather than seen in the original run. Nothing is committed.

**(a) Trace/payload test: a false alarm in the test's leak check**
- The check looked for each payload value as a plain substring of the trace logs. Those logs contain request durations, so a value like `2.812` also "matches" `12.8123ms`.
- The `Unsubscribe failed: A task was canceled` lines look like ordinary logged warnings from shutdown, not the assertion failure. The saved output has no assertion text, so this cause is inferred.
- The check now matches a value only when it isn't part of a longer number or a duration. It still catches real leaked values, and a new test covers both cases (the four false-match cases failed before the fix).

**(b) Walkthrough test: a product bug**
- I reproduced it once under load: `Timed out waiting for the live connection` after 1 min 43 s. The BFF lost the gateway during a restart and never reconnected.
- A test now forces the likely mechanism: one reconnect attempt is accepted and never answered. Before the fix the BFF was still disconnected after 60 s, with a healthy gateway back.
- I didn't capture which request hung in the load failure itself; about 90 further walkthrough runs didn't fail.
- **Fix:** if the gateway answers requests but the live connection stays `Reconnecting` for 35 s, the BFF now drops it and connects again. Consumers see it go stale, then resume.
- The 35 s is above the SDK's longest 30 s retry delay, so a normal reconnect isn't cut short. It's configurable as `Bff:ReconnectStallMs`.
- The walkthrough test itself is unchanged.

**Robustness:** 5 consecutive runs of the BFF project passed, 82/82 each, with the Gateway tests running in parallel. One run took 1 min 18 s against about 40 s for the others, and I didn't capture why.

**No regression:** the Release build has 0 warnings and 0 errors, and `dotnet format --verify-no-changes` is clean for both projects. I didn't run the solution-wide or npm checks; no npm files changed.

**Files changed**
- `examples/Moav.Examples.Bff/Hosting/BackgroundServices.cs`
- `examples/Moav.Examples.Bff/Hosting/BffOptions.cs`
- `examples/Moav.Examples.Bff/README.md`
- `tests/Moav.Examples.Bff.Tests/Hosting/BffTests.cs`
- `tests/Moav.Examples.Bff.Tests/Hosting/RecoveryTests.cs` (constructor update only)

**Suggested follow-up:** other users of `Moav.Client` can hit the same stuck reconnect. The better long-term fix is a deadline on each reconnect attempt in `src/Moav.Client`, which was outside the files I could edit.

The background load has now finished: all three Gateway test runs passed (exit code 0). This doesn't change the report above.
