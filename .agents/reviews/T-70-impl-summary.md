T-70 is implemented in `packages/client`, but `npm test` has one expected failure until a file outside my ownership is updated. Nothing is committed.

**Needed from the orchestrator:** in `contracts/fixtures/m4-parity/expected.json` (lines 154–155), change both `ts` `snapshotAfterReconnect` values from `null` to `4`. The M4 parity test still expects TypeScript to return no snapshot after a historical backfill; this task changes that, and it now returns 4 like C#. The comment in `scripts/m4-parity.mjs` (lines 213–215) and the "SDK differences" section of `docs/implementation/m4-evidence.md` also need updating.

**Results**

| Check | Result |
|---|---|
| Client tests | 668 passed, 1 skipped, 1 failed (the M4 parity test above) |
| Demo app tests (run separately) | 59 passed |
| Lint, format check, build of client and demo | clean |

No .NET projects changed, so I didn't run `dotnet test` or `dotnet format` on their own. No new packages or projects are needed, and `package-lock.json` is unchanged. There was no T-70 findings file.

**By acceptance criterion**
- **SDK-01, reads and discovery:** added current-report queries, lazy schema retrieval, descriptor lookup and search, stream resolution by selector, and typed reads and subscriptions. All are exported from the ESM entry point.
- **VAL-01 / SDK-02, typed data:** the shared typed-read cases pass, and invalid data is rejected before any snapshot, callback or iterator sees it.
- **SDK-02, cache:** optional and size-limited, evicting the least recently updated stream. The shared provenance cases pass.
- **REC-01, recovery:** a backfilling handle now gets a current-state snapshot. A snapshot arriving mid-scan no longer moves the checkpoint, which would have skipped history.
- **SDK-02, retries and disposal:** tests with controlled timers cover attempt limits, `Retry-After`, deadlines, the reconnect delays and repeated disposal. Existing tests cover same-key retries and the four-read limit.
- **SDK-01, compatibility:** the demo app builds and passes its tests with no changes.

**Choices to check in review**
- **Own schema validator (`json-schema.ts`):** it needs no dependency or `eval` and compares large numbers exactly. It has targeted tests but has **not** been run against the official JSON Schema test suite, so that is the main risk. Using a library instead means giving up some of the exact-number handling or adding custom code for it.
- **Typed signals:** values are checked against their logical type and your validator, not the report schema. A value recorded under an older catalog revision can't be verified, so a typed signal subscription faults on it.
- **Cache after disconnect:** values are kept and marked stale rather than removed.
- **Match with C#:** T-69 was still in progress, so compare the cache and typed-read behaviour once both are done.

Node 20 and a real browser were not exercised.
