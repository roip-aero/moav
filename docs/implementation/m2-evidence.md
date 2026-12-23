# M2 exit evidence

On 2026-12-23 the integrated tree at `370d1fc5ff27f4082a7945afb2fdbd52fcf1cef2` passed the M2 checks for [CAT-01 and OBS-02](requirements.md#requirements). T-30 through T-32 addressed the gate review's six high, seven medium and two low findings after T-23 through T-28. See the [roadmap](roadmap.md#m2--domain-rules-and-quality) for deferred work.

## Verification run

Windows x64 10.0.26300, .NET SDK 10.0.405, net10.0, Node 24.21.0, npm 11.19.0 and Vitest 4.1.12. These are the Windows rerun results. [GitHub Actions](../../.github/workflows/ci.yml) runs the broader Windows and Ubuntu matrix with Node 20 and 24 and a separate Ubuntu smoke job.

We ran the [fast gate](../../scripts/verify.ps1) by project path. Each build included restore. All 18 Release builds and formatting checks passed, including [Moav.Provider.Demo](../../providers/Moav.Provider.Demo/). The npm install, lint, formatting and workspace build passed. The initial sandboxed Demo restore and the Gateway restore inside npm test failed before testing. Both passed on retry with NuGet access. Node reported a nonfatal DEP0190 child-process warning.

```powershell
$projects = git ls-files '*.csproj'
foreach ($p in $projects) { dotnet build $p -c Release -warnaserror }
foreach ($p in $projects -like 'tests/*') { dotnet test --project $p -c Release --no-build }
foreach ($p in $projects) { dotnet format $p --verify-no-changes --no-restore }
npm ci --no-audit --no-fund
npm run lint
npm run format:check
npm run build
npm test
```

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| [Moav.Application.Tests](../../tests/Moav.Application.Tests/) | 261 | 0 | 0 |
| [Moav.Architecture.Tests](../../tests/Moav.Architecture.Tests/) | 47 | 0 | 0 |
| [Moav.Client.Tests](../../tests/Moav.Client.Tests/) | 263 | 0 | 0 |
| [Moav.Contracts.Tests](../../tests/Moav.Contracts.Tests/) | 86 | 0 | 0 |
| [Moav.Domain.Tests](../../tests/Moav.Domain.Tests/) | 34 | 0 | 0 |
| [Moav.Gateway.Tests](../../tests/Moav.Gateway.Tests/) | 126 | 0 | 0 |
| [Moav.Provider.Conformance.Tests](../../tests/Moav.Provider.Conformance.Tests/) | 78 | 0 | 0 |
| [Moav.Provider.SyntheticUavA.Tests](../../tests/Moav.Provider.SyntheticUavA.Tests/) | 56 | 0 | 0 |
| **.NET total** | **951** | **0** | **0** |
| [@moav/client](../../packages/client/test/) | 525 | 0 | 0 |
| [@moav/demo](../../apps/demo/) | 59 | 0 | 0 |
| **Vitest total** | **584** | **0** | **0** |

## Catalog and composition

[Catalog rules](../specification/contracts.md#catalog) and [composition rules](../specification/simulation.md#composition-rules) apply before readiness.

- [Resource identifiers](../../tests/Moav.Contracts.Tests/ResourceIdTests.cs) and [catalog conformance](../../tests/Moav.Application.Tests/CatalogConformanceTests.cs) exercise names, the 256-character signal limit and [invalid definitions](../../contracts/fixtures/catalog-conformance/invalid.json). [Compatibility tests](../../tests/Moav.Application.Tests/CatalogCompatibilityTests.cs) check stable meaning and ownership, display and path edits, and schema version changes against supplied history.
- The [two-origin fixture](../../contracts/fixtures/catalog-conformance/combined.json) reuses entity `pod`. Catalog conformance extracts only the declared array and fixed index `/box~1a/~0samples/1`, including absence for a short array. [Pointer tests](../../tests/Moav.Domain.Tests/JsonPointerTests.cs) cover escaping. [Schema path tests](../../tests/Moav.Application.Tests/CatalogSchemaPathTests.cs) exercise a Draft 2020-12 subset with object properties, required fields, array items, prefixItems, maxItems, local references, type, enum, const and composition constraints. Impossible indices, unsupported keywords, non-local references and excessive traversal fail before publication. This evidence covers those cases only.
- [Combined catalog tests](../../tests/Moav.Provider.Conformance.Tests/Composition/CatalogTests.cs) exercise collisions and distinct component revisions. [CompiledCatalog.TryGetReport](../../src/Moav.Application/Catalog/CompiledCatalog.cs) takes providerId and reportId. Read `ReportPlan.SourceRevision` (east-r2 or west-r2 in the fixture) separately from the combined revision (combined-r4).
- [Standalone conformance](../../tests/Moav.Provider.Conformance.Tests/Standalone/ProviderTests.cs) checks immutable metadata, replay, restart, cancellation and disposal. [Controlled sources](../../tests/Moav.Provider.Conformance.Tests/Fakes/ControlledSource.cs) drive [integration tests](../../tests/Moav.Provider.Conformance.Tests/Integration/IngestionTests.cs) alone and together. Eight reports per origin retain FIFO order and independent current state despite shared session, entity and slot names. [Failure tests](../../tests/Moav.Provider.Conformance.Tests/Composition/FailureTests.cs) exercise source recovery.
- [Merge tests](../../tests/Moav.Provider.Conformance.Tests/Composition/MergeTests.cs) preload two slots per ready source. They require A, B, station for slot 1 then the same order for slot 2, or A, station twice with B idle. With A's writer blocked, B then station still drain. This checks ready-source rotation without a wall-clock latency guarantee.

## Quality and sessions

[Quality rules](../specification/contracts.md#quality-and-restoration) are exercised by [QualityTests](../../tests/Moav.Application.Tests/QualityTests.cs) replaying the [controlled timeline](../../contracts/fixtures/quality/timeline.json).

| Case | Observed assertion |
| --- | --- |
| Invalid input and range | [Report validation](../../tests/Moav.Application.Tests/ReportValidationTests.cs) rejects invalid logical values atomically without consuming the identity. A schema-valid outlier remains valid with OutsideExpectedRange. |
| Missing time | Receipt time supplies the fallback. At 10:00:11Z the report carries SourceTimeUnavailable while the signal's own timestamp makes it late. |
| Present, null, absent | [State tests](../../tests/Moav.Domain.Tests/SignalStateCellTests.cs) preserve last valid through null and absence. Present and null refresh measurement receipt. Absence updates latest without refreshing it. |
| Freshness | Never received before a measurement. Receipt at 10:00:04Z remains fresh at 10:00:09Z and goes stale one tick later. [Policy tests](../../tests/Moav.Domain.Tests/FreshnessAndDuplicateTests.cs) also verify unknown without a threshold. |
| Late or equal time | Report and signal can arrive late independently. Last arrival remains visible without rolling back current. Ingestion sequence breaks equal-time ties. |
| Repetition and conflict | Equal values under distinct identities remain distinct. A replay leaves current and freshness unchanged. Changed content under the same identity adds an identity-conflict diagnostic. Object layout is immaterial and array order matters. |
| Session transition | Only a validated explicit new session can rewind its origin. Old or unannounced arrivals stay out of order. [Admission tests](../../tests/Moav.Application.Tests/StateAndAdmissionTests.cs) cover subsequent confirmation. The integration interruption test ages only B and prevents delayed old data from undoing its reset. |

The [FIFO window](../../src/Moav.Domain/Identity/DuplicateWindow.cs) defaults to [10,000 identities](../../src/Moav.Application/IngestionOptions.cs) across origins. The key combines provider, session, entity, report and nonempty observation ID. A hit does not renew the slot. Missing IDs, eviction and process restart limit detection. M3 must persist compatible catalogs, revisions, timestamps and history, verify restoration under a new gateway session and measure SQLite capacity, retention and query performance.

## Anomaly counts

For the [anomaly cases](../specification/simulation.md#anomaly-tests), [ScriptTests](../../tests/Moav.Provider.Conformance.Tests/Standalone/ScriptTests.cs) check injection and distinguish pause, silence and interruption. [IngestionTests](../../tests/Moav.Provider.Conformance.Tests/Integration/IngestionTests.cs) independently assert the following counts per origin in standalone and combined runs. Observed counts come from passing exact assertions.

| Measure in listed order | Expected | Observed |
| --- | --- | --- |
| Attempted, suppressed, emitted | 14, 4, 11 | 14, 4, 11 |
| Injected duplicate, delayed, malformed | 1, 1, 1 | 1, 1, 1 |
| Accepted, rejected for schema violation | 10, 1 | 10, 1 |
| Duplicate reports, identity conflicts, late reports | 2, 1, 1 | 2, 1, 1 |
| Late signals, null, absent, valid outside range, missing source time | 4, 1, 1, 1, 4 | 4, 1, 1, 1, 4 |
| Evictions with capacity four, standalone / combined total | 4 / 20 | 4 / 20 |

The extra emission is a replay. The gateway also marks conflicting reuse of corrected slot 5 as duplicate. The malformed attempt leaves state and sequence untouched. The [test pipeline](../../tests/Moav.Provider.Conformance.Tests/Integration/Pipeline.cs) sets channel capacity to one, subscription capacity to two and the duplicate window to four. The concurrent snapshot test verifies admission timestamps and visible loss for the slow reader.

## SDK fixtures and OpenAPI

[Shared values](../../contracts/fixtures/value-semantics/) drive [C# values](../../tests/Moav.Client.Tests/ValueSemanticsTests.cs), [TypeScript values](../../packages/client/test/value-semantics.test.ts), [C# quality](../../tests/Moav.Client.Tests/QualityFixtureTests.cs) and [TypeScript quality](../../packages/client/test/quality-fixtures.test.ts). These establish fixture parity only. During npm test, [node scripts/openapi.mjs --check](../../packages/client/scripts/openapi.mjs) in packages/client regenerated the Gateway v1 document and compared openapi-typescript output with [rest.ts](../../packages/client/src/generated/rest.ts). It exited 0 with no drift. Runtime validation remains in place.
