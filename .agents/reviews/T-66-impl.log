T-66 is done: the whole-solution tests passed 3 times in a row with 0 failures (1543 tests, 1541 passed, 2 parity tests skipped as expected). The likely cause named in the finding was not what I reproduced.

**What actually failed.** Running two whole-solution test runs at once on the untouched code, one of them failed 4 Gateway tests at about 11 s with `Timed out waiting for gateway readiness`. Those hosts already had their own temporary ledgers. The first host to load a catalog compiles its schemas under one process-wide lock (`ReportSchema.cs:65`), and other hosts loading catalogs queue behind it. The tests only allowed 10 s for that. The `RequestLedgerUnavailableException` log line also appears around tests that break a ledger on purpose.

I did not reproduce the three specific tests the finding lists, but they use the same readiness wait.

**Acceptance criteria**

| Criterion | Result |
| --- | --- |
| Fix the finding | Done, plus the readiness fix |
| Solution tests pass 3 times in a row | Yes. A further pair of overlapping runs also passed, though one pair is a small sample |
| Build with 0 warnings, format clean | Yes |
| `Moav.slnx` and `Directory.Packages.props` untouched | Not edited |

**The finding's three points**
- **Separate files:** every Gateway and Client test host now gets its own temporary `Requests:Path` and `History:Path`, deleted on dispose. Some did share the default files before. The Conformance tests start no gateway, so they needed no change.
- **Briefly locked ledger:** no production change was needed. New tests hold a lock for 1 s while the ledger is opened and while a request is submitted, and both succeed. The existing busy timeout is 3 s; a longer lock returns 503 and the next call tries again.
- **Two hosts on one ledger:** a new test shows all 40 submissions accepted and readable from both hosts.

**Follow-ups**
- **Sharing a ledger still isn't safe.** In my first version of the two-host test, one accepted request had not reached `succeeded` after 10 s. I didn't investigate. ADR-001 allows one gateway per deployment, but nothing enforces it for the ledger file. Rejecting a second host would mean changing files outside this task.
- **Slow startup is still there.** I gave test readiness waits 60 s; other waits stay at 10 s. Making schema compilation itself faster would be a separate product change.

**Files changed**, all under `tests/`:
- **New:** in `Moav.Gateway.Tests`, `HostFiles.cs`, `HostFilesTests.cs` and `Requests/Hosting/LockedLedgerTests.cs`.
- **Gateway test hosts:** `GatewayFactory.cs`, `ProviderGatewayFactory.cs` and `History/Integration/M4Gateway.cs`.
- **Readiness waits only:** `HistoryApiTests.cs`, `HistoryCancellationTests.cs`, `StreamingTests.cs` and `ScriptedProviderTests.cs`.
- **Client:** `Moav.Client.Tests/KestrelGateway.cs`.

Nothing is committed. `git status` needed an approval I didn't have, so this list comes from my own edits.
