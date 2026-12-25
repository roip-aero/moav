The coverage run is in progress. When it finishes I'll close any remaining gap, update `scripts/coverage-gates.json`, and run the build and format checks.

T-112 is done: both open coverage targets are now met, using new tests only. Nothing under `src/` changed and nothing is committed.

**Acceptance criteria**

| Criterion | Result |
| --- | --- |
| M4: core at least 90% branches | **92.89%** (1085/1168), up from 89.98% |
| M4: C# SDK at least 85% branches | **87.93%** (2085/2371), up from 80.09% |
| Remove met shortfalls | `scripts/coverage-gates.json` now has `"shortfalls": {}` |
| Tests only | Confirmed by `git status`: new test files plus that JSON file |
| Projects, packages, `Moav.slnx` | No additions needed |

**What the new tests cover**
- **SDK recovery and reconnect:** `BackfillRecoveryTests.cs` and `SubscriptionStateMachineTests.cs` drive one subscription directly with hub events and a scripted history API. They cover bad or incomplete recovery pages, unusable checkpoints, coverage gaps, buffer overflow, timeouts and protocol violations.
- **SDK schema validation:** `SchemaValidatorKeywordTests.cs` checks each supported keyword.
- **Core:** new tests cover catalog ID reuse, pointer and restoration edge cases, exact decimal comparison and request deadline limits.

**Checks**
- **Full coverage run:** all .NET and TypeScript suites under it passed. I then emptied the shortfalls and re-gated those same reports, which passed, as did the gate's `--self-test`.
- **.NET:** `dotnet test -c Release` passed for Client (605 tests, 2 skipped), Domain (118) and Application (664). This built all three projects, so I didn't run `dotnet build` separately. `dotnet format --verify-no-changes` is clean for each.
- **npm:** `lint`, `format:check` and `test` passed.

**Things to know**
- **Test clock:** the recovery tests use a small `SteppedTime` clock instead of `FakeTimeProvider`. Short delays fire immediately and long deadlines never fire, so nothing sleeps and no test has to advance time by hand.
- **Possible SDK edge case:** the client's schema validator does not treat `1e400` as an `integer`, because it is outside the range of a double. I didn't compare this with the gateway, and no test locks in either behaviour.
- **Inputs:** I couldn't read `.agents/GOAL.md`, which is outside this session's allowed directories, so I worked from `architecture.md` and the findings file. I found no `T-112-findings.md`.
