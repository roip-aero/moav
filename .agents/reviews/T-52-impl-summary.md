T-52 is implemented in the working tree and not committed. There was no `T-52-findings.md`, so there were no earlier blockers to fix.

**By acceptance criterion**

1. **Operation descriptors:** `ProviderCatalog` and `CatalogManifest` now take optional, immutable `Operations`. Existing operation-free fixtures load unchanged and serialize without an `operations` field.
2. **Catalog compilation:** input and output validators are prepared once through the existing Corvus path. Duplicate IDs, unknown origins, missing schemas, bad timeout ranges and unsupported targets are rejected. A null output is valid only if the schema explicitly declares null; report validation is unchanged.
3. **Execution port and synthetic catalog:** `IOperationExecutor` is optional, so read-only providers still work. `contracts/fixtures/requests/operations-catalog.json`, selected with `Provider:CatalogPath`, has five allowlisted operations: success, progress, failure, invalid output and null result. Unknown operations or extra fields such as scripts, destinations or UI hints are refused.
4. **Request contracts and ports:** added the submission, detail, event, progress, cancellation and outcome types. Ports cover admission, revision-checked writes, queries, recovery, retention and notifications. A table test covers all 64 state pairs.
5. **Wire fixtures and TypeScript types:** `wire.json`, `fingerprints.json` and a README fix the wire formats. `rest.ts` was regenerated with the operation types and passes the drift check.

**Choices the spec didn't settle** (please check these before the parallel M5 tasks start):
- A replayed submission returns `202` with `replayed: true`.
- The fingerprint includes `timeoutMs` as supplied, so omitting it differs from sending the default. Numbers compare by exact value.
- A result arriving at or after the deadline loses; the request becomes `timedOut`.
- `revision` is a decimal string.

**Test results** (Release, all passing)

| Suite | Tests |
|---|---|
| Contracts | 99 |
| Domain | 107 |
| Application | 400 |
| SyntheticUavA | 70 |
| Provider conformance | 78 |
| Architecture | 47 |
| Gateway | 186 |
| C# client | 300 |
| `@moav/client` | 561 |

`dotnet format --verify-no-changes` on the projects I changed, `npm run lint` and `npm run format:check` are clean. I wrote the tests after the implementation, not test-first.

**Files changed:** all are within your list.
- Contracts, provider abstractions, application catalog and request ports, and the request state machine under `src/`.
- `providers/Moav.Provider.SyntheticUavA/`.
- `contracts/fixtures/requests/`.
- New tests, plus one fixture link in the SyntheticUavA test `.csproj`.
- `rest.ts`.

**For the orchestrator:** no new projects or packages are needed.

**Follow-ups outside this task**
- `fingerprints.json` is only checked for being well-formed. The admission task has to implement the canonicalization and run the vectors.
- The host task should refuse a catalog that declares operations if the provider has no executor.
- The Demo provider's combined catalog drops operations.
- The catalog compatibility check doesn't yet require a new operation version when a definition changes. Restart recovery can still detect the change through `OperationPlan.Fingerprint`.
