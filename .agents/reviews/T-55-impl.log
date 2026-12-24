T-55 is implemented and all my verification passes. There was no `T-55-findings.md`, so there were no blockers to fix first. Nothing is committed, and no new projects or packages are needed.

**Per acceptance criterion**

1. **Idempotency:** an existing key resolves before the provider or capacity is checked. All shared fingerprint vectors pass, including reordered nested objects, changed array order, changed options and numbers beyond double precision.
2. **Validation and limits:** keys, registry, source ownership, version, target policy, entity type, schema, timeout and input limits are checked. Tests cover both sides of the 256 KiB, depth 32 and 256-character boundaries.
3. **Rejections:** 400, 404, 409, 422, 429 and 503 return bounded ProblemDetails and record nothing.
4. **Operations and submission:** `GET /operations` (search and source filter), `GET /operations/{id}` and `POST /requests` work. The 202, with `Location` and `requestId`, is sent only after commit, and concurrent equivalent submissions get one request.
5. **Cancel and queries:** cancel, list, detail and events work without a hub, with all six filter dimensions and cursor paging.
6. **OpenAPI:** every new route has response and error schemas. `rest.ts` is regenerated and the drift check passes.

**Test results**

| Check | Result |
| --- | --- |
| Application tests | 570 passed |
| Gateway tests | 235 passed, 1 skipped (the parity host test, run by its own script) |
| Architecture tests | 47 passed |
| `dotnet format` (four projects), `npm run lint`, `npm run format:check` | clean |
| `npm test` | client 562 passed, 1 skipped; demo 59 passed |

I wrote the test files before the implementation but didn't run them failing first.

**Files**
- **New:** `Requests/Admission/**` and `Requests/Queries/**` in Application, `Gateway/Api/RequestEndpoints.cs`, and tests under both `Requests/` test folders.
- **Edited:** `ApiProblems.cs`, `CatalogEndpoints.cs`, `GatewayApi.cs`, `WireSchema.cs` and `rest.ts`.

**Follow-ups**
- **Hosting is not wired up.** In the real gateway, the request routes answer `503 LEDGER_UNAVAILABLE` (`GET /operations` works). The hosting task needs to call `AddRequestApi(options)` and supply `IRequestAdmissionStore`, `IRequestQueries`, `IRequestNotifications`, `IAdmissionEnvironment` and `IRequestDispatch`. It also needs to start the dispatcher.
- **Integer validation rounds.** The shared schema validator accepts `1.000000000000000000001` where the schema says `integer`, so the provider would receive that value. The fix belongs in `Application/Catalog`, outside this task's files.

**Choices the spec didn't settle** (change any you'd prefer otherwise)
- Oversized or too-deep input, and over-long identifiers, return 400 `LIMIT_EXCEEDED`.
- A `timeoutMs` outside the operation's bounds returns 422 `VALIDATION_FAILED`.
- Unknown members in the submission body are rejected with 400, so a mistyped option isn't silently ignored.
- Numbers with an exponent longer than 15 digits are rejected with 400.
