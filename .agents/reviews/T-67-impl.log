T-67 is implemented: both new endpoints work, and builds, format checks and tests are clean. Nothing is committed, and no projects or packages need adding to `Moav.slnx` or `Directory.Packages.props`. There was no `T-67-findings.md` to fix first.

**By acceptance criterion**

1. **Current report and schema reads:** added `POST /current/reports/query` and `GET /schemas/{schemaId}/versions/{version}`.
   - Tests cover explicit entity selection, unavailable and restored state, malformed selections, unknown versions, other revisions and an invalid catalog.
   - The hub and the new report query now share one stream check in `LiveState`.
2. **Connection and selection ceilings:** the existing limits behaved correctly, so this only added tests.
   - They cover 500/501 and 2,000/2,001 signals in one request, 50/51 reports, replacement and rejected replacement, release on disconnect, and concurrent races with small limits.
   - The 30-connection boundary was already tested.
3. **History and export permits:** also tests only. All 16 query and 2 export slots are filled repeatedly and released by cancel, success and storage failure. Extra requests get a stable 429 with `Retry-After`, whatever application ID they send.
4. **Shared fixtures:** added `contracts/fixtures/sdk-parity/v1/`. C# tests check the reports, responses, typed reads and recovery snapshot against the real gateway. The cache provenance cases are only stated, not exercised by any test.
5. **TypeScript REST types:** regenerated `rest.ts` without hand edits, and the drift check passes.

**Test results**

| Check | Result |
| --- | --- |
| Gateway tests | 308 passed, 2 skipped |
| Contracts tests | 101 passed |
| `npm test` | client 582 passed, 1 skipped; demo 59 passed |
| Release build, `dotnet format`, lint, format check | clean |

**Before you merge**

- **TypeScript reading the fixture is unverified.** No TypeScript test files were in my scope, and my throwaway check needed an approval I couldn't get. A follow-up task should add a test in `packages/client/test`.
- **Only the active catalog revision serves schemas.** Any other returns 409 with a new code, `CATALOG_REVISION_UNAVAILABLE`. If clients need schemas for older history, the endpoint would have to read the history store.
- **The 31st connection gets no error code.** It is simply dropped. That falls short of "actionable limit errors" in `operations.md`. I left it because changing it could affect how the SDKs reconnect.
- **Tests came after the endpoint code**, not before it.
