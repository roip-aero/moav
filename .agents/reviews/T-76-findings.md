### H5. Request list queries can exhaust gateway memory with valid records

**Files:** `src/Moav.Infrastructure.Sqlite/Requests/SqliteRequestLedger.Reads.cs:67–72`, `src/Moav.Infrastructure.Sqlite/Requests/SqliteRequestLedger.Rows.cs:65–107`, `src/Moav.Application/Requests/Queries/RequestQueryService.cs:25–26`

The summary endpoint reads complete stored requests, including input and result JSON, parses and clones those documents, and only then projects them to summaries.

A legal 500-record page containing 1 MiB outputs and 256 KiB inputs represents approximately 625 MiB of raw payload before temporary strings, JSON metadata and cloning overhead. Concurrent list requests or broad SDK watch reconciliation can exhaust process memory despite the response containing no payloads.

**Minimal fix:** Add a summary-specific ledger projection that selects only summary fields and derives `hasResult` using `result IS NOT NULL`. Avoid constructing `StoredRequest` for list queries.

Violates the bounded-resource expectations in `docs/specification/operations.md:26–29` and `docs/specification/verification.md:30`.

### M4. Output validation omits the required nesting-depth ceiling

**Files:** `src/Moav.Application/Requests/Execution/ExecutionOutcomes.cs:48–50`, `src/Moav.Infrastructure.Sqlite/Requests/SqliteRequestLedger.Rows.cs:22`

Successful output is checked against byte size and schema, with no equivalent of the input depth check.

An operation with a permissive output schema can return a small JSON document nested more than 32 levels deep. The dispatcher accepts it. A sufficiently deep document can then exceed the serializer or ledger reader’s depth limit, making the result unreadable or preventing completion from committing.

**Minimal fix:** Enforce the depth-32 ceiling before validating or persisting provider output. Convert violations to `PROVIDER_OUTPUT_INVALID` with uncertain effect. Test depths 32 and 33 and a provider-created document deeper than the storage reader accepts.

Violates `docs/specification/operations.md:26`.

### M5. Explicitly nullable schemas using `allOf` reject valid results

**File:** `src/Moav.Application/Catalog/NullDeclaration.cs:38`

The null-declaration walker traverses `anyOf`, `oneOf` and local references, but skips `allOf`.

For example, the output schema `{"allOf":[{"type":"null"}]}` explicitly declares null and accepts it under JSON Schema. The operation nevertheless fails with `PROVIDER_OUTPUT_INVALID` because `declaresNullOutput` is false.

**Minimal fix:** Traverse `allOf` branches as well, retaining the prepared validator as the final validity check. Add cases for nested composition and local references.

Violates T-52 and OPS-02’s explicitly declared null requirement.

### M6. Equivalent numeric inputs can produce different synthetic execution outcomes

**File:** `providers/Moav.Provider.SyntheticUavA/SyntheticOperations.cs:72`

The fingerprint canonicalizer treats `5`, `5.0` and `5e0` as the same numeric value. JSON Schema integer constraints also permit mathematically integral values. The synthetic handler uses `JsonElement.TryGetInt32`, which rejects decimal and exponent spellings.

An otherwise valid `a.generate-sample` submission with `count: 5.0` can fail inside the provider, while `count: 5` succeeds. Retrying the former with the same key and the latter representation replays the failure.

**Minimal fix:** Read mathematically integral JSON numbers using exact decimal normalization and enforce the handler’s integer range after normalization. Exercise equivalent representations through admission and actual provider execution.

### M11. Acceptance time and deadline are calculated before ledger contention

**Files:** `src/Moav.Application/Requests/Admission/RequestAdmissionService.cs:76–95`, `src/Moav.Infrastructure.Sqlite/Requests/SqliteRequestLedger.cs:81–94`

Admission captures `now` and calculates the deadline before acquiring the SQLite writer lock or starting the admission transaction.

A submission with a short timeout can wait behind another writer longer than its entire timeout, commit successfully, and immediately become TimedOut without ever receiving its execution budget after durable acceptance. The stored acceptance time also predates the actual admission transaction.

**Minimal fix:** Calculate acceptance time and deadline within the successful admission transaction after acquiring the writer lock and resolving the key and capacity checks. Add a blocked-writer test with controlled time.

Violates T-53 and T-54’s total deadline measured from acceptance.

