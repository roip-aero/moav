T-86 is done and the changes are uncommitted in the worktree. Seven of the eight verify commands pass. I couldn't run `npm ci`: it was blocked because it needs approval. This task changes no `package.json` or lockfile, but the orchestrator's run will be the first real check of that step.

**Results**
- **Build and format:** the .NET build has 0 warnings and `dotnet format` is clean. `npm run lint`, `format:check` and `build` pass.
- **.NET tests:** 2,262 total, 2,258 passed, 4 skipped, 0 failed. That held for three runs in a row, plus one more after the docs.
- **npm tests:** `@moav/client` 712 passed and 1 skipped, `@moav/demo` 217 passed, also three runs plus one.
- **One earlier failure:** `RequestParityTests` failed once. It's a known load flake with a 200 ms request timeout. I now run my C# walkthrough on its own so it adds no load to that test; the timeout itself is unchanged.

**Acceptance criteria**

| Criterion | Outcome |
| --- | --- |
| DEMO-01 | Walkthrough passes in both SDKs with history on. The requirement stays **Partial** until the M8 demonstration in the Vue app. |
| REL-01, SIM-01 | Interrupting B leaves A and the station running, and B recovers with no duplicate update. SIM-01 is passed; REL-01 stays **Partial** (endurance and deployment recovery). |
| OPS-03 | Two clients see scenario and pause changes, in request history and health events. |
| BFF | Two consumers over three origins; cancelling one leaves the other live. |
| PRV-01 | Each standalone restart works with the same client code, and old history keeps its origin and revision. |
| SIM-02 | All 12 anomaly cases pass through the gateway with exact counts. |
| Docs | Roadmap, requirements, the M7 evidence record and the provider start instructions are written. API-01 stays **Partial** because `/system/capabilities` doesn't exist. SUB-01 is passed. |
| Gate findings | H5 and H6 are covered by the new tests. The backlog test (M6) now proves every producer was blocked. |

No product bug turned up and no product code changed. No benchmark was run.

**Check before merging:** the roadmap status line says M0 to M7 are verified in CI, as you asked. I couldn't confirm that, and the new walkthroughs and anomaly tests have only run locally on Windows, so the next sentence says so. Remove that qualifier once CI passes.

**Files**
- **New:**
  - `tests/Moav.Provider.Conformance.Tests/Gateway/`
  - `tests/Moav.Client.Tests/M7/`
  - `tests/Moav.Examples.Bff.Tests/M7/`
  - `packages/client/test/m7-walkthrough.test.ts`
  - `docs/implementation/evidence/m7/README.md`
- **Changed:**
  - `IsolationTests.cs` and the Conformance `.csproj`
  - `roadmap.md`, `requirements.md`, `development.md`

**For the orchestrator:** no new projects or packages. The Conformance test project now references `Moav.Client` and `Moav.Gateway`, plus the already central `Microsoft.AspNetCore.Mvc.Testing`.
