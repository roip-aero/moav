T-97's documents are written and the solution and npm checks pass, but some runbook commands could not be run as written, and one test failed intermittently. Nothing is committed.

**Needs your attention**
- **Intermittent log test:** `Moav.AppHost.Tests` failed once in six runs: a BFF log line contained the text of a reading value. It may be a false match inside a timestamp, but I haven't ruled out a real payload leak. I didn't change the test or the BFF.
- **CI wording:** you asked for "M0 to M8 are implemented and verified in CI". I wrote "implemented" and limited the CI claim, because CI doesn't run the Playwright workflows and I couldn't check its results for M8.
- **One-command start:** the Aspire AppHost only runs source A with history off, so it can't show the seven workflows. The runbook uses one command for the gateway and one for the app. Fixing this means changing `AppHost.cs`, which isn't in my file list.
- **Port 5080:** a process I didn't start was holding it, possibly another session's gateway. I left it running.

**Acceptance criteria**

| Criterion | Status |
| --- | --- |
| DOC-01 exit record | Done: `docs/implementation/m8-evidence.md` has commands, environment, results, the seven workflows, what wasn't run and limits. Exact .NET SDK and Edge versions aren't recorded. |
| Live demo runbook | Written in `apps/demo/README.md` and `docs/development.md`, **only partly run as written** (below). |
| Roadmap | M8 exit notes, status line and remaining-milestones table updated. No new M7 claims. |
| Requirements | M8 table added. APP-01 and DEMO-01 are marked passed locally, APP-02 stays Partial (a saturated BFF consumer wasn't shown). I also corrected API-01's outdated "`/system/capabilities` is not implemented". |
| Links and checks | Targets checked by hand. I fixed two existing broken links to a deleted `live-signal.spec.ts`. |
| `Moav.slnx`, packages | No changes needed. |

**Test results**

| Check | Result |
| --- | --- |
| `dotnet build` (Release) | 0 warnings, 0 errors |
| `dotnet test` (solution, run twice) | 2,404 passed, 0 failed, 4 skipped each time |
| `dotnet format`, `npm run lint`, `npm run format:check` | Clean |
| `npm test` | 980 Vitest passed and 1 skipped, plus 2 Node tests passed |
| Playwright | 30 of 30 passed; the workflow 7 command also passed on its own |

**Not run**
- **Permission refused:** `npm ci`, `node scripts/m8-walkthrough.mjs`, HTTP probes, and pointing the app at another port.
- **Gateway commands:** the `Demo` command failed on port 5080 as written. It and the three standalone commands started with `--urls=http://127.0.0.1:5081` added.
- **BFF:** it stayed connected through all three standalone restarts on port 5081.
- **Manual demo:** nobody has clicked through the runbook by hand, so **rehearse it before presenting**. The app was only exercised against a gateway by Playwright.
